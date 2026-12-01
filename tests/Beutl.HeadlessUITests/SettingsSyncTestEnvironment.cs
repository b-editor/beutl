using System.Reactive.Subjects;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using Beutl.Api.Services;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Api.SettingsSync;
using Beutl.ViewModels.SettingsPages;
using Microsoft.Extensions.Time.Testing;

namespace Beutl.HeadlessUITests;

// One settings sync environment for the Account page tests: a home of its own under the test run's BEUTL_HOME, with its
// own configuration and keymap, and the real service against the unit tests' in-memory server. Synced values are applied
// on the UI thread, as in the app. The clock moves only when a test moves it, so no edit is pushed by itself.
internal sealed class SettingsSyncTestEnvironment : IDisposable
{
    public const string Account = "user-1";

    public SettingsSyncTestEnvironment(
        FakeSettingsSyncServer server, FakeTimeProvider time, string machineName, OSPlatform? platform = null)
    {
        Server = server;
        Home = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"settings-sync-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Home);
        // Makes the configuration save itself on every change, as the app's does.
        Configuration.Save(Path.Combine(Home, "settings.json"));
        Store = new SettingsSyncLocalStore(Home, "test");
        Service = new SettingsSyncService(
            Store,
            Configuration,
            new ContextCommandManager(new ContextCommandSettingsStore(Path.Combine(Home, "keymap.json"))),
            Accounts,
            RunOnUiThread,
            time,
            SettingsSyncEnvironmentIdentity.Create(machineName, (platform ?? OSPlatform.Windows).ToString(), Home),
            "1.0.0-test");
        Service.Start();
        SignIn();
    }

    public FakeSettingsSyncServer Server { get; }

    public string Home { get; }

    public GlobalConfiguration Configuration { get; } = new();

    public SettingsSyncLocalStore Store { get; }

    // The account the service syncs as.
    public BehaviorSubject<SettingsSyncAccount?> Accounts { get; } = new(null);

    // Whether the page is signed in. The app derives both from one signed-in user.
    public BehaviorSubject<bool> SignedIn { get; } = new(false);

    public SettingsSyncService Service { get; }

    public string Id => Service.EnvironmentId;

    public SettingsSyncStatus Status => Service.Status.Value;

    public IReadOnlyList<SettingsSyncOutboxEntry> Outbox => Store.Locked(() => Store.ReadOutbox().Entries);

    public void SignIn()
    {
        Accounts.OnNext(new SettingsSyncAccount(Account, Server.For(Account)));
        SignedIn.OnNext(true);
    }

    public void SignOut()
    {
        Accounts.OnNext(null);
        SignedIn.OnNext(false);
    }

    public SettingsSyncSectionViewModel CreateSection() => new(Service, SignedIn);

    public void Dispose()
    {
        Service.Dispose();
        Accounts.Dispose();
        SignedIn.Dispose();
        try
        {
            Directory.Delete(Home, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The run's BEUTL_HOME is deleted with the assembly.
        }
    }

    private static Task RunOnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }
}
