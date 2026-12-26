using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;

namespace Beutl.UnitTests.Api.SettingsSync;

// Settings sync lists each environment's installed packages and suggests the ones other environments use (#5195),
// against the in-memory server and a fake of each home's packages and of the account's library.
[TestFixture]
public sealed class SettingsSyncPackagesTests
{
    private const string Account = "user-1";
    private const string Environments = SettingsSyncEnvironmentsDocument.DocumentName;
    private const string Settings = SettingsSyncSettingsDocument.DocumentName;
    private const string Keymap = SettingsSyncKeymapDocument.DocumentName;
    private const string List = "LIST";

    private readonly List<SettingsSyncTestProcess> _processes = [];
    private readonly List<string> _homes = [];

    // The account's library.
    private HashSet<string> _library = null!;
    private FakeSettingsSyncServer _server = null!;

    [SetUp]
    public void SetUp()
    {
        _server = new FakeSettingsSyncServer();
        _library = [];
    }

    [TearDown]
    public void TearDown()
    {
        foreach (SettingsSyncTestProcess process in _processes)
            process.Dispose();
        _processes.Clear();

        foreach (string home in _homes)
        {
            if (Directory.Exists(home))
                Directory.Delete(home, recursive: true);
        }

        _homes.Clear();
    }

    [Test]
    public async Task An_environment_lists_its_packages_by_name_and_follows_an_install_and_an_uninstall()
    {
        Pc pc = await LaunchEnabledAsync("PC-1", "Zeta", "alpha", "Beta");
        Assert.That(CloudPackages(pc), Is.EqualTo(new[] { "alpha 1.0.0", "Beta 1.0.0", "Zeta 1.0.0" }));

        pc.Packages.Install("Gamma", "2.1.0");
        int mark = _server.Requests.Count;
        await TimerAsync(pc);

        Assert.Multiple(() =>
        {
            Assert.That(
                _server.Requests.Skip(mark),
                Is.EqualTo(new[] { List, $"GET {Environments}", $"PUT {Environments}" })
            );
            Assert.That(
                CloudPackages(pc),
                Is.EqualTo(new[] { "alpha 1.0.0", "Beta 1.0.0", "Gamma 2.1.0", "Zeta 1.0.0" })
            );
        });

        // An uninstall, and an update of another package.
        pc.Packages.Uninstall("alpha");
        pc.Packages.Install("Beta", "1.1.0");
        await TimerAsync(pc);

        Assert.Multiple(() =>
        {
            Assert.That(CloudPackages(pc), Is.EqualTo(new[] { "Beta 1.1.0", "Gamma 2.1.0", "Zeta 1.0.0" }));
            Assert.That(
                pc.Service.GetEnvironments().Single().Packages,
                Is.EqualTo(
                    new[]
                    {
                        new SettingsSyncEnvironmentPackage("Beta", "1.1.0"),
                        new SettingsSyncEnvironmentPackage("Gamma", "2.1.0"),
                        new SettingsSyncEnvironmentPackage("Zeta", "1.0.0"),
                    }
                )
            );
        });
    }

    // The packages come in another order on every read. The list is uploaded only when it names other packages.
    [Test]
    public async Task A_cycle_with_the_same_packages_does_not_upload_environments()
    {
        Pc pc = await LaunchEnabledAsync("PC-1", "Zeta", "alpha", "Beta");
        int reads = pc.Packages.InstalledReads;
        int mark = _server.Requests.Count;

        for (int i = 0; i < 3; i++)
            await TimerAsync(pc);

        Assert.Multiple(() =>
        {
            Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List, List, List }));
            Assert.That(pc.Packages.InstalledReads, Is.GreaterThanOrEqualTo(reads + 3));
        });

        // A full cycle reads the document, and has nothing to write to it.
        mark = _server.Requests.Count;
        await pc.Process.SyncAsync();
        Assert.That(
            _server.Requests.Skip(mark),
            Is.EqualTo(new[] { $"GET {Environments}", $"GET {Settings}", $"GET {Keymap}" })
        );
    }

    [Test]
    public async Task A_package_another_environment_uses_is_suggested_when_the_library_has_it()
    {
        _library.UnionWith(["Alpha", "Beta", "Common"]);
        // Local.Only was installed from a file there: the library does not have it.
        Pc first = await LaunchEnabledAsync("PC-1", "Beta", "Alpha", "Common", "Local.Only");
        Pc second = await LaunchEnabledAsync("PC-2", "common");

        Assert.Multiple(() =>
        {
            Assert.That(second.Suggestions, Is.EqualTo(new[] { new[] { "Alpha", "Beta" } }));
            Assert.That(second.Packages.LibraryRequests, Is.EqualTo(1));
            // The first environment was alone when it turned sync on.
            Assert.That(first.Suggestions, Is.Empty);
            Assert.That(first.Packages.LibraryRequests, Is.Zero);
        });
    }

    [Test]
    public async Task A_package_is_suggested_once_and_a_new_one_makes_a_new_set()
    {
        _library.UnionWith(["Alpha", "Beta"]);
        Pc first = await LaunchEnabledAsync("PC-1", "Alpha");
        Pc second = await LaunchEnabledAsync("PC-2");

        // Full cycles and a light one, with nothing new.
        await second.Process.SyncAsync();
        await TimerAsync(second);
        await second.Process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.Suggestions, Is.EqualTo(new[] { new[] { "Alpha" } }));
            Assert.That(second.Packages.LibraryRequests, Is.EqualTo(1));
        });

        first.Packages.Install("Beta");
        await first.Process.SyncAsync();
        await TimerAsync(second);
        await second.Process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.Suggestions, Is.EqualTo(new[] { new[] { "Alpha" }, new[] { "Beta" } }));
            Assert.That(second.Packages.LibraryRequests, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task A_candidate_the_library_does_not_have_is_asked_about_once()
    {
        // Installed from a file on the other environment.
        await LaunchEnabledAsync("PC-1", "Local.Only");
        Pc second = await LaunchEnabledAsync("PC-2");

        await second.Process.SyncAsync();
        await TimerAsync(second);
        await second.Process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.Suggestions, Is.Empty);
            Assert.That(second.Packages.LibraryRequests, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task With_no_candidate_the_library_is_not_asked()
    {
        _library.Add("Alpha");
        Pc first = await LaunchEnabledAsync("PC-1", "Alpha");
        Pc second = await LaunchEnabledAsync("PC-2", "Alpha");

        await second.Process.SyncAsync();
        await first.Process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.Suggestions, Is.Empty);
            Assert.That(second.Suggestions, Is.Empty);
            Assert.That(first.Packages.LibraryRequests + second.Packages.LibraryRequests, Is.Zero);
        });
    }

    // Removing a package here must not bring a suggestion to install it again.
    [Test]
    public async Task A_package_removed_here_is_not_suggested()
    {
        _library.Add("Alpha");
        await LaunchEnabledAsync("PC-1", "Alpha");
        Pc second = await LaunchEnabledAsync("PC-2", "Alpha");

        second.Packages.Uninstall("Alpha");
        await TimerAsync(second);
        await second.Process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudPackages(second), Is.Empty);
            Assert.That(second.Suggestions, Is.Empty);
            Assert.That(second.Packages.LibraryRequests, Is.Zero);
        });
    }

    // What was suggested is kept in the home, apart from the state that turning sync off starts over.
    [Test]
    public async Task Turning_sync_off_and_on_and_a_restart_do_not_suggest_again()
    {
        _library.Add("Alpha");
        await LaunchEnabledAsync("PC-1", "Alpha");
        Pc second = await LaunchEnabledAsync("PC-2");
        Assert.That(second.Suggestions, Has.Count.EqualTo(1));

        await second.Service.DisableAsync();
        await EnableAsync(second);
        second.Process.Dispose();
        Pc restarted = Launch(second.Process.Home, "PC-2", second.Packages);
        await restarted.Service.LastTriggeredSync;

        Assert.Multiple(() =>
        {
            Assert.That(second.Suggestions, Has.Count.EqualTo(1));
            Assert.That(restarted.Suggestions, Is.Empty);
            Assert.That(second.Packages.LibraryRequests, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task An_entry_without_the_list_has_no_packages()
    {
        _library.Add("Alpha");
        // A build from before the list registered PC-1.
        Pc old = Launch(NewHome(), "PC-1", packages: null);
        await EnableAsync(old);
        Pc pc = await LaunchEnabledAsync("PC-2", "Alpha");

        Assert.Multiple(() =>
        {
            Assert.That(Entry(old).ContainsKey("packages"), Is.False);
            Assert.That(
                pc.Service.GetEnvironments().Single(environment => !environment.IsThisEnvironment).Packages,
                Is.Empty
            );
            Assert.That(pc.Suggestions, Is.Empty);
            Assert.That(pc.Packages.LibraryRequests, Is.Zero);
        });
    }

    // Entries are patched, never rebuilt.
    [Test]
    public async Task A_build_that_does_not_list_packages_keeps_the_list_of_its_entry()
    {
        Pc pc = await LaunchEnabledAsync("PC-1", "Alpha");
        pc.Process.Dispose();

        // The same home under a build from before the list, a minute later: it writes its lastSyncAt.
        var old = new SettingsSyncTestProcess(_server, pc.Process.Home, "PC-1");
        _processes.Add(old);
        old.Time.Advance(TimeSpan.FromMinutes(1));
        int mark = _server.Requests.Count;
        old.SignIn(Account);
        await old.Service.LastTriggeredSync;

        Assert.Multiple(() =>
        {
            Assert.That(old.EnvironmentId, Is.EqualTo(pc.Process.EnvironmentId));
            Assert.That(_server.Requests.Skip(mark), Does.Contain($"PUT {Environments}"));
            Assert.That(CloudPackages(pc), Is.EqualTo(new[] { "Alpha 1.0.0" }));
        });
    }

    [Test]
    public async Task A_list_that_names_the_same_packages_keeps_what_another_build_wrote_in_it()
    {
        Pc pc = await LaunchEnabledAsync("PC-1", "Alpha");
        _server.Update(Account, Environments, content => Entry(content, pc)["packages"]![0]!["source"] = "store");

        // A rename writes the entry again.
        await pc.Service.RenameEnvironmentAsync("Studio");

        Assert.Multiple(() =>
        {
            Assert.That(Entry(pc)["name"]!.GetValue<string>(), Is.EqualTo("Studio"));
            Assert.That(Entry(pc)["packages"]![0]!["source"]!.GetValue<string>(), Is.EqualTo("store"));
        });
    }

    [Test]
    public async Task Items_of_a_list_that_are_not_packages_are_left_out()
    {
        _library.UnionWith(["Alpha", "Unversioned"]);
        Pc first = await LaunchEnabledAsync("PC-1");
        _server.Update(Account, Environments, content =>
            Entry(content, first)["packages"] = new JsonArray(
                new JsonObject { ["name"] = "Alpha", ["version"] = "1.0.0" },
                JsonValue.Create("text"),
                null,
                new JsonObject { ["version"] = "2.0.0" },
                new JsonObject { ["name"] = 5 },
                new JsonObject { ["name"] = "Unversioned" }
            )
        );
        Pc second = await LaunchEnabledAsync("PC-2");

        Assert.Multiple(() =>
        {
            Assert.That(
                second.Service.GetEnvironments().Single(environment => !environment.IsThisEnvironment).Packages,
                Is.EqualTo(
                    new[]
                    {
                        new SettingsSyncEnvironmentPackage("Alpha", "1.0.0"),
                        new SettingsSyncEnvironmentPackage("Unversioned", ""),
                    }
                )
            );
            Assert.That(second.Suggestions, Is.EqualTo(new[] { new[] { "Alpha", "Unversioned" } }));
        });

        // A list that is no list at all.
        _server.Update(Account, Environments, content => Entry(content, first)["packages"] = "text");
        await second.Process.SyncAsync();
        Assert.That(
            second.Service.GetEnvironments().Single(environment => !environment.IsThisEnvironment).Packages,
            Is.Empty
        );
    }

    [Test]
    public async Task Packages_that_cannot_be_read_leave_the_list_as_it_is_and_suggest_nothing()
    {
        _library.UnionWith(["Alpha", "Beta"]);
        Pc first = await LaunchEnabledAsync("PC-1", "Alpha");
        first.Packages.Unreadable = true;
        await LaunchEnabledAsync("PC-2", "Beta");

        // A rename writes the entry, and its cycle reads what the other environment listed.
        await first.Service.RenameEnvironmentAsync("Studio");

        Assert.Multiple(() =>
        {
            Assert.That(Entry(first)["name"]!.GetValue<string>(), Is.EqualTo("Studio"));
            Assert.That(CloudPackages(first), Is.EqualTo(new[] { "Alpha 1.0.0" }));
            Assert.That(first.Suggestions, Is.Empty);
            Assert.That(first.Packages.LibraryRequests, Is.Zero);
        });
    }

    [Test]
    public async Task While_sync_is_off_nothing_is_listed_or_suggested()
    {
        _library.UnionWith(["Alpha", "Delta"]);
        Pc first = await LaunchEnabledAsync("PC-1", "Alpha");
        Pc second = Launch(NewHome(), "PC-2", NewPackages("Beta"));
        await second.Service.LastTriggeredSync;
        int mark = _server.Requests.Count;

        await second.Process.SyncAsync();
        await TimerAsync(second);

        Assert.Multiple(() =>
        {
            Assert.That(_server.Requests.Skip(mark), Is.Empty);
            Assert.That(second.Suggestions, Is.Empty);
            Assert.That(second.Packages.InstalledReads, Is.Zero);
            Assert.That(second.Packages.LibraryRequests, Is.Zero);
        });

        // On, and off again: what it listed stays, and nothing more is listed or suggested.
        await EnableAsync(second);
        await second.Service.DisableAsync();
        second.Packages.Install("Gamma");
        first.Packages.Install("Delta");
        await first.Process.SyncAsync();
        mark = _server.Requests.Count;

        await second.Process.SyncAsync();
        await TimerAsync(second);

        Assert.Multiple(() =>
        {
            Assert.That(_server.Requests.Skip(mark), Is.Empty);
            Assert.That(CloudPackages(second), Is.EqualTo(new[] { "Beta 1.0.0" }));
            Assert.That(second.Suggestions, Is.EqualTo(new[] { new[] { "Alpha" } }));
            Assert.That(second.Packages.LibraryRequests, Is.EqualTo(1));
        });
    }

    // What was suggested belongs to the home, as the outbox does.
    [Test]
    public async Task Two_processes_on_one_home_suggest_a_package_once()
    {
        _library.Add("Alpha");
        await LaunchEnabledAsync("PC-1", "Alpha");
        string home = NewHome();
        FakeSettingsSyncPackages packages = NewPackages();
        Pc one = Launch(home, "PC-2", packages);
        Pc two = Launch(home, "PC-2", packages);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        packages.BeforeLibraryAnswers = async () =>
        {
            asked.TrySetResult();
            await answer.Task;
        };

        // The first process is held while it asks for the library. The second asks too, and suggests.
        Task enabling = EnableAsync(one);
        await asked.Task;
        packages.BeforeLibraryAnswers = null;
        await two.Process.SyncAsync();
        answer.SetResult();
        await enabling;

        Assert.Multiple(() =>
        {
            Assert.That(two.Suggestions, Is.EqualTo(new[] { new[] { "Alpha" } }));
            Assert.That(one.Suggestions, Is.Empty);
            Assert.That(packages.LibraryRequests, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task A_library_that_cannot_be_asked_suggests_nothing_until_environments_is_read_again()
    {
        _library.Add("Alpha");
        await LaunchEnabledAsync("PC-1", "Alpha");
        Pc second = Launch(NewHome(), "PC-2", NewPackages());
        second.Packages.LibraryFails = true;

        await EnableAsync(second);

        Assert.Multiple(() =>
        {
            Assert.That(second.Process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(second.Suggestions, Is.Empty);
            Assert.That(second.Packages.LibraryRequests, Is.EqualTo(1));
        });

        // Nothing changed, so a light cycle does not read the document, and the library is not asked.
        second.Packages.LibraryFails = false;
        int mark = _server.Requests.Count;
        await TimerAsync(second);

        Assert.Multiple(() =>
        {
            Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List }));
            Assert.That(second.Suggestions, Is.Empty);
            Assert.That(second.Packages.LibraryRequests, Is.EqualTo(1));
        });

        await second.Process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.Suggestions, Is.EqualTo(new[] { new[] { "Alpha" } }));
            Assert.That(second.Packages.LibraryRequests, Is.EqualTo(2));
        });
    }

    // The answer is the library of the account that asked.
    [Test]
    public async Task An_answer_that_arrives_after_the_account_signed_out_is_dropped()
    {
        _library.Add("Alpha");
        await LaunchEnabledAsync("PC-1", "Alpha");
        Pc second = Launch(NewHome(), "PC-2", NewPackages());
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        second.Packages.BeforeLibraryAnswers = async () =>
        {
            asked.TrySetResult();
            await answer.Task;
        };

        Task enabling = EnableAsync(second);
        await asked.Task;
        second.Packages.BeforeLibraryAnswers = null;
        second.Process.SignOut();
        answer.SetResult();
        await enabling;
        Assert.That(second.Suggestions, Is.Empty);

        // Nothing was recorded, so the packages are suggested once the account is back.
        second.Process.SignIn(Account);
        await second.Service.LastTriggeredSync;
        Assert.That(second.Suggestions, Is.EqualTo(new[] { new[] { "Alpha" } }));
    }

    // The app starts to listen a moment after the service starts. What a cycle finds until then is not used up.
    [Test]
    public async Task Without_a_listener_nothing_is_looked_for_and_the_first_listener_gets_the_set()
    {
        _library.Add("Alpha");
        await LaunchEnabledAsync("PC-1", "Alpha");
        FakeSettingsSyncPackages packages = NewPackages();
        var process = new SettingsSyncTestProcess(_server, NewHome(), "PC-2", packages: packages);
        _processes.Add(process);
        process.SignIn(Account);
        await process.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        Assert.That(packages.LibraryRequests, Is.Zero);

        var pc = new Pc(process, packages);
        process.Service.PackagesSuggested += (_, names) => pc.Suggest(names);
        int mark = _server.Requests.Count;
        await TimerAsync(pc);

        Assert.Multiple(() =>
        {
            // The light cycle reads no document: the look was still owed.
            Assert.That(_server.Requests.Skip(mark), Is.EqualTo(new[] { List }));
            Assert.That(pc.Suggestions, Is.EqualTo(new[] { new[] { "Alpha" } }));
            Assert.That(packages.LibraryRequests, Is.EqualTo(1));
        });
    }

    // Quitting while the library is asked must not use the set up for a notification nobody sees.
    [Test]
    public async Task An_answer_that_arrives_after_the_app_quit_is_dropped()
    {
        _library.Add("Alpha");
        await LaunchEnabledAsync("PC-1", "Alpha");
        Pc second = Launch(NewHome(), "PC-2", NewPackages());
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        second.Packages.BeforeLibraryAnswers = async () =>
        {
            asked.TrySetResult();
            await answer.Task;
        };

        Task enabling = EnableAsync(second);
        await asked.Task;
        second.Packages.BeforeLibraryAnswers = null;
        second.Process.Dispose();
        answer.SetResult();
        await enabling;
        Assert.That(second.Suggestions, Is.Empty);

        // Nothing was recorded, so the next start suggests the package.
        Pc restarted = Launch(second.Process.Home, "PC-2", second.Packages);
        await restarted.Service.LastTriggeredSync;
        Assert.That(restarted.Suggestions, Is.EqualTo(new[] { new[] { "Alpha" } }));
    }

    // The timer's light cycle, ten minutes after the last cycle ended.
    private static async Task TimerAsync(Pc pc)
    {
        pc.Process.Time.Advance(SettingsSyncService.PeriodicInterval);
        await pc.Service.LastTriggeredSync;
    }

    // A new home with the packages installed, signed in and with sync on.
    private async Task<Pc> LaunchEnabledAsync(string machineName, params string[] installed)
    {
        Pc pc = Launch(NewHome(), machineName, NewPackages(installed));
        await EnableAsync(pc);
        return pc;
    }

    // The first environment fills the cloud; the others take what is there.
    private Task EnableAsync(Pc pc) =>
        pc.Service.EnableAsync(
            _server.Read(Account, Environments) is null
                ? SettingsSyncEnableChoice.ReplaceCloud
                : SettingsSyncEnableChoice.UseCloud
        );

    // A signed-in process. Without packages it is a build that does not list them.
    private Pc Launch(string home, string machineName, FakeSettingsSyncPackages? packages)
    {
        var process = new SettingsSyncTestProcess(_server, home, machineName, packages: packages);
        _processes.Add(process);
        var pc = new Pc(process, packages);
        process.Service.PackagesSuggested += (_, names) => pc.Suggest(names);
        process.SignIn(Account);
        return pc;
    }

    private FakeSettingsSyncPackages NewPackages(params string[] installed)
    {
        var packages = new FakeSettingsSyncPackages(_library);
        foreach (string name in installed)
            packages.Install(name);

        return packages;
    }

    private string NewHome()
    {
        string home = Path.Combine(Path.GetTempPath(), "beutl-settings-sync-" + Guid.NewGuid().ToString("N"));
        _homes.Add(home);
        return home;
    }

    private JsonObject Entry(Pc pc) => Entry(_server.Read(Account, Environments)!, pc);

    private static JsonObject Entry(JsonObject content, Pc pc) =>
        content["environments"]![pc.Process.EnvironmentId]!.AsObject();

    // The packages the environment's entry lists in the cloud, each as "name version".
    private string[] CloudPackages(Pc pc) =>
        [.. Entry(pc)["packages"]!.AsArray().Select(item => $"{item!["name"]} {item["version"]}")];

    // One process, the packages of its home and the suggestions its service raised.
    private sealed class Pc(SettingsSyncTestProcess process, FakeSettingsSyncPackages? packages)
    {
        private readonly List<string[]> _suggestions = [];

        public SettingsSyncTestProcess Process { get; } = process;

        public SettingsSyncService Service => Process.Service;

        public FakeSettingsSyncPackages Packages =>
            packages ?? throw new InvalidOperationException("This build lists no packages.");

        public IReadOnlyList<string[]> Suggestions
        {
            get
            {
                lock (_suggestions)
                    return [.. _suggestions];
            }
        }

        public void Suggest(IReadOnlyList<string> names)
        {
            lock (_suggestions)
                _suggestions.Add([.. names]);
        }
    }
}
