using System.Text.Json.Nodes;
using Beutl.Api.Services;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Extensibility;
using Beutl.Serialization;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.UnitTests.Api.SettingsSync;

// An extension as its author writes it (#5194): a preference for every computer, a value of the computer, and a
// setting that declares nothing.
internal sealed class SyncTestExtension : Extension
{
    public override SyncTestSettings Settings { get; } = new();
}

internal sealed partial class SyncTestSettings : ExtensionSettings
{
    public SyncTestSettings()
    {
        ScanProperties<SyncTestSettings>();
        ShowHints.ValueChanged += (_, _) => OnChanged();
        ThreadCount.ValueChanged += (_, _) => OnChanged();
        ExecutablePath.ValueChanged += (_, _) => OnChanged();
    }

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> ShowHints { get; } = Property.CreateValue(true);

    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<int> ThreadCount { get; } = Property.CreateValue(4);

    public IProperty<string> ExecutablePath { get; } = Property.CreateValue("");
}

// The scope on the class, with one setting that says otherwise and one that opts out.
internal sealed class ClassScopedTestExtension : Extension
{
    public override ClassScopedTestSettings Settings { get; } = new();
}

[SyncScope(SettingSyncScope.PerEnvironment)]
internal sealed partial class ClassScopedTestSettings : ExtensionSettings
{
    public ClassScopedTestSettings()
    {
        ScanProperties<ClassScopedTestSettings>();
        BufferSize.ValueChanged += (_, _) => OnChanged();
        Label.ValueChanged += (_, _) => OnChanged();
        CachePath.ValueChanged += (_, _) => OnChanged();
    }

    public IProperty<int> BufferSize { get; } = Property.CreateValue(64);

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<string> Label { get; } = Property.CreateValue("label");

    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string> CachePath { get; } = Property.CreateValue("");
}

// An extension that declares no scope at all: none of its settings is synced.
internal sealed class UndeclaredTestExtension : Extension
{
    public override UndeclaredTestSettings Settings { get; } = new();
}

internal sealed partial class UndeclaredTestSettings : ExtensionSettings
{
    public UndeclaredTestSettings()
    {
        ScanProperties<UndeclaredTestSettings>();
        Count.ValueChanged += (_, _) => OnChanged();
    }

    public IProperty<int> Count { get; } = Property.CreateValue(1);
}

// Its settings never say that they changed, as a settings class need not: nothing saves them on a change.
internal sealed class QuietTestExtension : Extension
{
    public override QuietTestSettings Settings { get; } = new();
}

internal sealed partial class QuietTestSettings : ExtensionSettings
{
    public QuietTestSettings()
    {
        ScanProperties<QuietTestSettings>();
    }

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<int> Level { get; } = Property.CreateValue(1);
}

// An extension whose type was renamed: it names the type it was.
[FormerPersistedName("[Beutl.UnitTests]Beutl.UnitTests.Api.SettingsSync:FormerSyncTestExtension")]
internal sealed class RenamedSyncTestExtension : Extension
{
    public const string FormerName = "Beutl.UnitTests.Api.SettingsSync.FormerSyncTestExtension";

    public override SyncTestSettings Settings { get; } = new();
}

// A test process that also syncs the settings of its extensions (#5194): its own extension registry and package
// manager, which keeps the extensions' settings in the home's extensionsSettings.json. Without the document it is a
// build from before the document existed.
internal sealed class SettingsSyncExtensionTestProcess : IDisposable
{
    private int _nextPackageId = 1;

    // The extensions given are loaded before the document is made, as those of a Beutl that started long ago are. Load
    // brings one in later, as startup does.
    public SettingsSyncExtensionTestProcess(
        FakeSettingsSyncServer server,
        string home,
        string machineName,
        IReadOnlyList<Extension>? loaded = null,
        bool withDocument = true
    )
    {
        Directory.CreateDirectory(home);
        Extensions = new ExtensionProvider(new ExtensionConfig());
        Packages = new PackageManager(
            new InstalledPackageRepository(),
            Extensions,
            new ContextCommandManager(
                new ContextCommandSettingsStore(Path.Combine(home, "extension-keymap.json")),
                new NotificationService()
            ),
            apiApplication: null!,
            services: new ServiceCollection().BuildServiceProvider(),
            updateConfig: new UpdateConfig(),
            settingsStore: new ExtensionSettingsStore(SettingsPath(home))
        );
        foreach (Extension extension in loaded ?? [])
            Load(extension);

        Process = new SettingsSyncTestProcess(
            server,
            home,
            machineName,
            additionalDocuments: withDocument ? [new SettingsSyncExtensionSettingsDocument(Packages)] : null
        );
    }

    public SettingsSyncTestProcess Process { get; }

    public ExtensionProvider Extensions { get; }

    public PackageManager Packages { get; }

    public SettingsSyncService Service => Process.Service;

    public string EnvironmentId => Process.EnvironmentId;

    public IReadOnlyList<SettingsSyncOutboxEntry> Outbox => Process.Outbox;

    public static string SettingsPath(string home) => Path.Combine(home, "extensionsSettings.json");

    // The key of a setting of an extension.
    public static string Key<TExtension>(string setting)
        where TExtension : Extension => $"{typeof(TExtension).FullName}.{setting}";

    public Task SyncAsync() => Process.SyncAsync();

    // Loads the extension as a package's. The result is the package's id, to unload it by.
    public int Load(Extension extension)
    {
        int packageId = _nextPackageId++;
        Packages.LoadBuiltInExtensions(packageId, [extension], null);
        return packageId;
    }

    // The same, and waits for what the document's news of the extension starts in the service.
    public async Task<int> LoadAsync(Extension extension)
    {
        int packageId = Load(extension);
        await Service.LastLocalSourceApply;
        return packageId;
    }

    public void Unload(int packageId) => Extensions.RemoveExtensions(packageId);

    // The cycle the end of an edit's window starts.
    public async Task DebouncedSyncAsync()
    {
        Process.Time.Advance(SettingsSyncService.DebounceDelay);
        await Service.LastTriggeredSync;
    }

    // A setting as a process starting now reads it from the home's extensionsSettings.json, or null when the file has
    // none.
    public JsonNode? Saved<TExtension>(string setting)
        where TExtension : Extension =>
        JsonHelper.JsonRestore(SettingsPath(Process.Home)) is JsonObject file
            ? file[typeof(TExtension).FullName!]?[setting]?.DeepClone()
            : null;

    public void Dispose() => Process.Dispose();
}

// The server, the homes and the processes of one test.
internal sealed class SettingsSyncExtensionTestWorld : IDisposable
{
    public const string Account = "user-1";
    public const string Document = SettingsSyncExtensionSettingsDocument.DocumentName;

    private readonly List<SettingsSyncExtensionTestProcess> _processes = [];
    private readonly List<string> _homes = [];

    public FakeSettingsSyncServer Server { get; } = new();

    public string NewHome()
    {
        string home = Path.Combine(Path.GetTempPath(), "beutl-settings-sync-" + Guid.NewGuid().ToString("N"));
        _homes.Add(home);
        return home;
    }

    // Signed in, with the cycle the sign-in starts finished. Sync is as the home left it: off on a new home.
    public async Task<SettingsSyncExtensionTestProcess> LaunchAsync(
        string home,
        string machineName,
        IReadOnlyList<Extension>? loaded = null,
        bool withDocument = true
    )
    {
        var process = new SettingsSyncExtensionTestProcess(Server, home, machineName, loaded, withDocument);
        _processes.Add(process);
        process.Process.SignIn(Account);
        await process.Service.LastTriggeredSync;
        return process;
    }

    // A new home with sync turned on for every document.
    public async Task<SettingsSyncExtensionTestProcess> LaunchEnabledAsync(
        string machineName,
        SettingsSyncEnableChoice choice,
        params Extension[] loaded
    )
    {
        SettingsSyncExtensionTestProcess process = await LaunchAsync(NewHome(), machineName, loaded);
        await process.Service.EnableAsync(choice);
        return process;
    }

    // Ends a process, as closing Beutl does. Its home stays.
    public void Close(SettingsSyncExtensionTestProcess process)
    {
        _processes.Remove(process);
        process.Dispose();
    }

    // The document in the cloud, or null when the cloud has none.
    public JsonObject? Cloud() => Server.Read(Account, Document);

    public JsonObject CloudValues() => Cloud()!["values"]!.AsObject();

    // A key's default in the cloud, or null when it has none.
    public JsonNode? CloudDefault(string key) => CloudValues()[key]?["default"];

    public bool CloudHasDefault(string key) => CloudValues()[key] is JsonObject slots && slots.ContainsKey("default");

    // An environment's own value of a key in the cloud, or null when it has none.
    public JsonNode? CloudOwn(string key, string environmentId) => CloudValues()[key]?["environments"]?[environmentId];

    public bool CloudHasOwn(string key, string environmentId) =>
        CloudValues()[key]?["environments"] is JsonObject own && own.ContainsKey(environmentId);

    public void Dispose()
    {
        foreach (SettingsSyncExtensionTestProcess process in _processes)
            process.Dispose();

        foreach (string home in _homes)
        {
            if (Directory.Exists(home))
                Directory.Delete(home, recursive: true);
        }
    }
}
