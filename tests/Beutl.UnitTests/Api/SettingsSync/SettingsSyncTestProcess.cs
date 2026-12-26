using System.Reactive.Subjects;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Api.Services;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Serialization;
using Microsoft.Extensions.Time.Testing;

namespace Beutl.UnitTests.Api.SettingsSync;

// One Beutl process on a home: its own GlobalConfiguration on the home's settings.json, its own keymap store on the home's
// keymap.json with one registered command, and a settings sync service that applies on the calling thread and keeps
// time on a fake clock. Two of them on one home are two processes; two homes are two environments, on Windows unless
// given another platform, and on a machine that is told by its name unless given a machine id. It syncs settings and
// the shortcuts, and the documents it is given after them. Without packages it is a build that does not list them.
internal sealed class SettingsSyncTestProcess : IDisposable
{
    public const string ServerKey = "test";

    public SettingsSyncTestProcess(
        FakeSettingsSyncServer server,
        string home,
        string machineName,
        OSPlatform? platform = null,
        string? machineId = null,
        IReadOnlyList<SettingsSyncDocument>? additionalDocuments = null,
        ISettingsSyncPackageSource? packages = null
    )
    {
        Server = server;
        Home = home;
        Directory.CreateDirectory(home);
        string settings = Path.Combine(home, "settings.json");
        // Either one makes the configuration save itself on every change, as the app's does.
        if (File.Exists(settings))
            Configuration.Restore(settings);
        else
            Configuration.Save(settings);

        Commands = new ContextCommandManager(
            new ContextCommandSettingsStore(Path.Combine(home, "keymap.json")),
            new Beutl.Services.NotificationService()
        );
        Commands.Register(new SettingsSyncTestCommands());
        Store = new SettingsSyncLocalStore(home, ServerKey);
        Service = new SettingsSyncService(
            Store,
            Configuration,
            Commands,
            Accounts,
            action =>
            {
                Action? before = BeforeNextUiAction;
                BeforeNextUiAction = null;
                before?.Invoke();
                action();
                return Task.CompletedTask;
            },
            Time,
            SettingsSyncEnvironmentIdentity.Create(
                machineName,
                (platform ?? OSPlatform.Windows).ToString(),
                home,
                machineId
            ),
            "1.0.0-test",
            additionalDocuments,
            packages
        );
        Service.Start();
    }

    public FakeSettingsSyncServer Server { get; }

    public string Home { get; }

    public GlobalConfiguration Configuration { get; } = new();

    public ContextCommandManager Commands { get; }

    public SettingsSyncLocalStore Store { get; }

    public BehaviorSubject<SettingsSyncAccount?> Accounts { get; } = new(null);

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));

    public SettingsSyncService Service { get; }

    // Runs once, right before the next action the service runs on the UI thread, such as an apply: an edit the user makes
    // between a cycle's background work and that action.
    public Action? BeforeNextUiAction { get; set; }

    public string EnvironmentId => Service.EnvironmentId;

    public SettingsSyncStatus Status => Service.Status.Value;

    public ContextCommandEntry Command => Commands.GetDefinitions<SettingsSyncTestCommands>().Single();

    public IReadOnlyList<SettingsSyncOutboxEntry> Outbox => Store.Locked(() => Store.ReadOutbox().Entries);

    public KeyGesture?[] WindowsGestures => GesturesOn(OSPlatform.Windows);

    public KeyGesture?[] GesturesOn(OSPlatform platform) =>
        [.. Command.KeyGestures.Where(gesture => gesture.Platform == platform).Select(gesture => gesture.KeyGesture)];

    public void SignIn(string account) => Accounts.OnNext(new SettingsSyncAccount(account, Server.For(account)));

    public void SignOut() => Accounts.OnNext(null);

    public Task SyncAsync() => Service.SyncNowAsync();

    // The value of a setting here, as settings.json writes it.
    public JsonNode? Value(string key)
    {
        int dot = key.IndexOf('.');
        ConfigurationBase section = Configuration.Sections.Single(s => s.Key == key[..dot]).Config;
        return CoreSerializer.SerializeToJsonObject(section)[key[(dot + 1)..]]?.DeepClone();
    }

    // Every Shared setting here, as settings.json writes it.
    public Dictionary<string, string> SharedValues() =>
        SettingsSyncScopes
            .All.Where(pair => pair.Value == SettingSyncScope.Shared)
            .ToDictionary(pair => pair.Key, pair => Value(pair.Key)?.ToJsonString() ?? "null");

    public void Dispose()
    {
        Service.Dispose();
        Accounts.Dispose();
    }
}
