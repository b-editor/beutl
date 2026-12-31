using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Controls.Styling.Themes;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Core.RuntimeComponents;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.HeadlessUITests;

/// <summary>The settings page that lists the software that is installed while Beutl runs.</summary>
[TestFixture]
public sealed class ComponentsSettingsPageTests
{
    private const long Megabyte = 1024 * 1024;

    private string _home = null!;
    private RuntimeComponentManager _components = null!;

    [SetUp]
    public void SetUp()
    {
        _home = Directory.CreateTempSubdirectory("beutl-components-").FullName;
        _components = new RuntimeComponentManager(_home, () => new FakeServer(_ => throw new AssertionException("Nothing is to be downloaded.")));
    }

    [TearDown]
    public void TearDown()
    {
        _components.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    [AvaloniaTest]
    public async Task A_row_says_what_is_there_and_offers_what_can_be_done()
    {
        FakeComponent component = Add("FFmpeg", "Reads media", 215 * Megabyte);
        using ComponentsSettingsPageViewModel page = CreatePage();
        ComponentRowViewModel row = await SingleRowAsync(page);

        await AssertRowAsync(new("8.1.4", component.Directory), null,
            ComponentRowState.Installed, "Reads media · 8.1.4 · 215 MB", ComponentStrings.Installed, null, "reinstall open uninstall");
        await AssertRowAsync(new("8.1.3", component.Directory), new("8.1.4", null, IsUpdate: true),
            ComponentRowState.Outdated, "Reads media · 8.1.3 · 215 MB", ComponentStrings.UpdateAvailable, ExtensionsStrings.Update, "reinstall open uninstall");
        // Other programs can use it too, so Beutl does not remove it.
        await AssertRowAsync(new("8.1.3", "/opt/tool", RuntimeComponentOrigin.PackageManager) { Provider = "Homebrew" }, null,
            ComponentRowState.Installed, "Reads media · 8.1.3 · Homebrew", ComponentStrings.Installed, null, "reinstall open");
        await AssertRowAsync(new("8.1.2", "/usr/lib", RuntimeComponentOrigin.External), null,
            ComponentRowState.External, "Reads media · 8.1.2 · /usr/lib", ComponentStrings.FromSystem, null, "reinstall open");
        await AssertRowAsync(new(null, null, RuntimeComponentOrigin.Bundled), null,
            ComponentRowState.Installed, "Reads media", ComponentStrings.Installed, null, "");
        // Another Beutl can take the files away while they are counted.
        await AssertRowAsync(new("8.1.4", Path.Combine(_home, "gone")), null,
            ComponentRowState.Installed, "Reads media · 8.1.4", ComponentStrings.Installed, null, "reinstall open uninstall");

        component.Found = null;
        Directory.Delete(component.Directory, recursive: true);
        await AssertRowAsync(null, new("8.1.4", 87 * Megabyte),
            ComponentRowState.Missing, $"Reads media · {string.Format(ComponentStrings.DownloadSize, "87 MB")}", null, ExtensionsStrings.Install, "");
        // Beutl cannot use it either, and without a button there would be no way out.
        component.Looking = Task.FromException(new InvalidOperationException("It crashes."));
        await AssertRowAsync(new("8.1.4", component.Directory), null, ComponentRowState.Missing, "Reads media", null, ExtensionsStrings.Install, "");

        async Task AssertRowAsync(
            RuntimeComponentInfo? found, RuntimeComponentRelease? release,
            ComponentRowState state, string detail, string? label, string? action, string menu)
        {
            component.Found = found;
            component.Release = release;
            row.Refresh();
            await row.Refreshing;
            ComponentRowDisplay display = row.Display.Value;
            string[] offered = [display.CanReinstall ? "reinstall" : "", display.CanOpenFolder ? "open" : "", display.CanUninstall ? "uninstall" : ""];
            Assert.That((display.State, display.Detail, display.Label, display.Action, string.Join(' ', offered.Where(item => item != ""))),
                Is.EqualTo((state, detail, label, action, menu)));
        }
    }

    [AvaloniaTest]
    public async Task A_row_installs_and_shows_why_that_failed_until_it_works()
    {
        FakeComponent component = Add("FFmpeg", "Reads media", when: RuntimeComponentAutoInstall.Never);
        component.Installing = (_, _) => throw new RuntimeComponentException("No luck.");
        using ComponentsSettingsPageViewModel page = CreatePage();
        ComponentRowViewModel row = await SingleRowAsync(page);
        Assert.That((row.Display.Value.State, row.Display.Value.IsAccent), Is.EqualTo((ComponentRowState.Missing, true)));

        row.Act();
        await HeadlessTestHelpers.WaitUntilAsync(() => row.Display.Value.IsFailed);
        Assert.That((row.Display.Value.Message, row.Display.Value.Action), Is.EqualTo(("No luck.", ComponentStrings.Retry)));

        component.Installing = null;
        row.Act();
        await HeadlessTestHelpers.WaitUntilAsync(() => row.Display.Value.State == ComponentRowState.Installed);
        Assert.That(row.Display.Value.HasMessage, Is.False);

        component.Uninstalling = () => throw new RuntimeComponentException("In use.") { Kind = RuntimeComponentFailureKind.InUse };
        await row.Uninstall();
        await HeadlessTestHelpers.WaitUntilAsync(() => row.Display.Value.State == ComponentRowState.Installed);
        Assert.That(row.Display.Value.Message, Is.EqualTo(ComponentStrings.FailureInUse));

        component.Uninstalling = null;
        await row.Uninstall();
        await HeadlessTestHelpers.WaitUntilAsync(() => row.Display.Value.State == ComponentRowState.Missing);
        Assert.That(row.Display.Value.HasMessage, Is.False);
    }

    [AvaloniaTest]
    public async Task One_button_installs_all_that_is_missing()
    {
        FakeComponent[] components = [Add("Node.js"), Add("CEF"), Add("FFmpeg", when: RuntimeComponentAutoInstall.AtStartup)];
        using ComponentsSettingsPageViewModel page = CreatePage();
        ComponentSectionViewModel section = page.Sections.Value.Single();
        await RefreshedAsync(page);
        Assert.That(section.Rows.Select(row => row.Installation.Name), Is.EqualTo(new[] { "FFmpeg", "CEF", "Node.js" }));
        Assert.That(section.AllAction.Value, Is.EqualTo(ComponentStrings.InstallAll));

        section.ActOnAll();
        await HeadlessTestHelpers.WaitUntilAsync(() => components.All(component => component.IsInstalled));
        await HeadlessTestHelpers.WaitUntilAsync(() => section.AllAction.Value is null && page.Total.Value is not null);
    }

    // The settings window keeps the rows when the user goes on to another page of it.
    [AvaloniaTest]
    public async Task A_failure_is_told_by_a_notification_once_another_page_is_shown()
    {
        FakeComponent component = Add("FFmpeg");
        component.Installing = (_, _) => throw new RuntimeComponentException("No luck.");
        RuntimeComponentInstaller installer = _components.Find("FFmpeg")!;
        using var notifications = new NotificationCapture();
        using var notifier = new RuntimeComponentNotifier(_components, notifications);
        using ComponentsSettingsPageViewModel model = CreatePage(notifier);
        var window = new Window { Content = new ComponentsSettingsPage { DataContext = model }, Width = 760, Height = 620 };
        using var host = new ControlHost(window);
        HeadlessTestHelpers.Render(3);

        await installer.InstallAsync(reinstall: false, CancellationToken.None);
        int whileShown = notifications.All.Count;
        window.Content = null;
        HeadlessTestHelpers.Render(3);
        await installer.InstallAsync(reinstall: false, CancellationToken.None);

        Assert.That((whileShown, notifications.All.Count), Is.EqualTo((0, 1)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task A_slow_lookup_holds_only_its_own_component_until_the_record_is_written(bool installed)
    {
        var owner = new NamedExtension("Tool");
        ExtensionGuard.SetPackage(owner, new LocalPackage { Name = "Test.Tool" });
        var pending = new List<Task>();
        using var recorder = new ExtensionComponentRecorder(_components, _home) { Schedule = start => pending.Add(start()) };
        var first = new TaskCompletionSource<RuntimeComponentInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var info = new RuntimeComponentInfo("1.0", Path.Combine(_home, "tool"));
        int calls = 0;
        var tool = new ScriptedComponent(() => Interlocked.Increment(ref calls) switch
        {
            1 => first.Task,
            2 => Task.FromResult<RuntimeComponentInfo?>(installed ? null : info),
            3 => throw new IOException("Lookup failed."),
            _ => Task.FromResult<RuntimeComponentInfo?>(installed ? info : null)
        });
        RuntimeComponentInstaller installer = _components.Register(tool, owner);
        try
        {
            var other = new FakeComponent(Path.Combine(_home, "other"), "TOOL");
            other.Put();
            _components.Register(other, owner);

            await HeadlessTestHelpers.WaitUntilAsync(() => _components.Records.GetInstalled().Any(r => r.Id == other.Id), pump: false);
            Assert.That(_components.Records.GetInstalled().Single().Id, Is.EqualTo(other.Id));

            // Reinstall skips the installer's own check. Only the recorder consults the component.
            await installer.InstallAsync(reinstall: true, CancellationToken.None);
            await installer.InstallAsync(reinstall: true, CancellationToken.None);
            Assert.That(calls, Is.EqualTo(1));
        }
        finally
        {
            first.SetResult(installed ? null : info);
            await Task.WhenAll(pending).WaitAsync(TestLimits.Hang);
        }

        Assert.That(calls, Is.EqualTo(4));
        Assert.That(_components.Records.GetInstalled().Select(r => r.Id),
            Is.EquivalentTo(installed ? new[] { "tool", "TOOL" } : new[] { "TOOL" }));
    }

    private enum Outcome { Present, Missing, Throw, ThrowAsync }

    private sealed class Lookup(RuntimeComponent component, Func<Task> start, Outcome outcome, string directory)
    {
        public RuntimeComponent Component => component;
        public string Id => component.Id;
        public Outcome Result => outcome;
        public string Directory => directory;
        public Task? Running { get; private set; }
        public TaskCompletionSource<RuntimeComponent> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<RuntimeComponentInfo?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Start() => Running = start();

        public Task<RuntimeComponentInfo?> Find(RuntimeComponent actual)
        {
            Entered.SetResult(actual);
            return outcome == Outcome.Throw ? throw new IOException("Lookup failed.") : Answer.Task;
        }
    }

    [Test]
    public async Task Replacement_lookups_follow_event_order([Range(0, 29)] int seed)
    {
        var random = new Random(seed);
        var owner = new NamedExtension("Tool");
        ExtensionGuard.SetPackage(owner, new LocalPackage { Name = "Test.Tool" });
        var scheduled = new Queue<Func<Task>>();
        using var recorder = new ExtensionComponentRecorder(_components, _home) { Schedule = scheduled.Enqueue };
        // Identify the event even when several callbacks consult the same component instance.
        var active = new AsyncLocal<Lookup>();
        var pending = new List<Lookup>();
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        int sequence = 0;
        string[] ids = ["tool", "TOOL", "voice"];

        // End the old registration while the replacement is waiting. A fresh install must
        // still queue behind the replacement, even after the old callback has cleaned up.
        Register("tool", Outcome.Missing);
        await StartAsync(pending[0]);
        _components.Unregister(pending[0].Component);
        Register("tool", Outcome.Present);
        await StartAsync(pending[1]);
        await FinishAsync(pending[0]);
        await InstallAsync("tool");
        await StartAsync(pending[^1]);
        Register("TOOL", Outcome.Present);
        await StartAsync(pending[^1]);
        await FinishAsync(pending[^1]);

        for (int step = 0; step < 40; step++)
        {
            string id = ids[random.Next(ids.Length)];
            RuntimeComponentInstaller? installer = _components.Find(id);
            switch (random.Next(5))
            {
                case 0 when installer != null:
                    _components.Unregister(installer.Component);
                    CaptureRegistrations();
                    if (random.Next(2) == 0)
                        Register(id);
                    break;
                case 0 or 1 when installer == null:
                    Register(id);
                    break;
                case 1:
                    await InstallAsync(id);
                    break;
                default:
                    if (pending.Count > 0)
                        await AdvanceAsync();
                    break;
            }
        }

        while (pending.Count > 0)
            await AdvanceAsync();

        void Register(string id, Outcome? result = null)
        {
            ScriptedComponent component = null!;
            component = new ScriptedComponent(() => active.Value!.Find(component), id);
            _components.Register(component, owner);
            CaptureRegistrations(result);
        }

        void CaptureRegistrations(Outcome? last = null)
        {
            foreach (RuntimeComponentInstaller installer in _components.Installers)
                Capture(installer.Component, scheduled.Count == 1 ? last : null);
            Assert.That(scheduled, Is.Empty);
        }

        async Task InstallAsync(string id)
        {
            RuntimeComponentInstaller installer = _components.Find(id)!;
            await installer.InstallAsync(reinstall: true, CancellationToken.None);
            Capture(installer.Component);
            Assert.That(scheduled, Is.Empty);
        }

        void Capture(RuntimeComponent component, Outcome? result = null)
        {
            pending.Add(new Lookup(component, scheduled.Dequeue(), result ?? (Outcome)random.Next(4),
                Path.Combine(_home, $"lookup-{sequence++}")));
        }

        async Task AdvanceAsync()
        {
            Lookup[] choices = pending.Where(item => item.Running == null || item.Entered.Task.IsCompleted).ToArray();
            Lookup next = choices[random.Next(choices.Length)];
            if (next.Running == null)
                await StartAsync(next);
            else
                await FinishAsync(next);
        }

        async Task StartAsync(Lookup item)
        {
            active.Value = item;
            item.Start();
            if (pending.First(other => other.Id == item.Id) != item)
                Assert.That(item.Entered.Task.IsCompleted, Is.False, $"Seed {seed}, {item.Directory} overtook its predecessor");
            else
                await CheckHeadAsync(item.Id);
        }

        async Task CheckHeadAsync(string id)
        {
            while (pending.FirstOrDefault(item => item.Id == id) is { Running: not null } head)
            {
                RuntimeComponent actual = await head.Entered.Task.WaitAsync(TestLimits.Hang);
                Assert.That(actual, Is.SameAs(head.Component), $"Seed {seed}, {head.Directory}");
                if (head.Result == Outcome.Throw)
                {
                    // A synchronous exception can already have released the next lookup.
                    await VerifyAsync(head);
                    continue;
                }

                Assert.That(pending.Any(other => other != head && other.Id == id && other.Entered.Task.IsCompleted),
                    Is.False, $"Seed {seed}, overlapping lookups for {id}");
                return;
            }
        }

        async Task FinishAsync(Lookup item)
        {
            if (item.Result == Outcome.ThrowAsync)
                item.Answer.SetException(new IOException("Lookup failed."));
            else if (item.Result == Outcome.Present)
            {
                expected[item.Id] = item.Directory;
                item.Answer.SetResult(new RuntimeComponentInfo("1.0", item.Directory));
            }
            else
            {
                expected.Remove(item.Id);
                item.Answer.SetResult(null);
            }

            await VerifyAsync(item);
            await CheckHeadAsync(item.Id);
        }

        async Task VerifyAsync(Lookup item)
        {
            await item.Running!.WaitAsync(TestLimits.Hang);
            pending.Remove(item);
            Assert.That(_components.Records.GetInstalled().Select(r => (r.Id, r.Directory)),
                Is.EquivalentTo(expected.Select(pair => (pair.Key, pair.Value))), $"Seed {seed}, {item.Directory}, {item.Result}");
        }
    }

    [Test]
    public async Task A_late_installation_records_what_the_current_component_finds()
    {
        bool[] options = [false, true];
        var combinations = new List<(bool SameFolder, bool Present, bool Throws, bool OldFindsFiles)>();
        foreach (bool sameFolder in options)
            foreach (bool present in options)
                foreach (bool throws in options)
                    foreach (bool oldFindsFiles in options)
                        combinations.Add((sameFolder, present, throws, oldFindsFiles));

        int ready = 0;
        var allReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?>[] runs = [.. combinations.Select(combination =>
            Task.Factory.StartNew(() => RunAsync(combination), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap())];

        await allReady.Task.WaitAsync(TestLimits.Hang);
        go.SetResult();

        string?[] problems = await Task.WhenAll(runs).WaitAsync(TestLimits.Hang);
        string[] failed = [.. problems.Where(problem => problem is not null).Select(problem => problem!)];
        Assert.That(failed, Is.Empty, string.Join(Environment.NewLine, failed));

        async Task<string?> RunAsync((bool SameFolder, bool Present, bool Throws, bool OldFindsFiles) combination)
        {
            bool sameFolder = combination.SameFolder;
            bool present = combination.Present;
            bool throws = combination.Throws;
            bool oldFindsFiles = combination.OldFindsFiles;
            string label = $"folder={(sameFolder ? "same" : "other")}, software there={present}, first lookup={(throws ? "throws" : "answers")}, old finds files={oldFindsFiles}";
            string home = Directory.CreateTempSubdirectory("beutl-components-late-").FullName;
            var components = new RuntimeComponentManager(home,
                () => new FakeServer(_ => throw new AssertionException("Nothing is to be downloaded.")));
            var pending = new List<Task>();
            var pendingLock = new object();
            ExtensionComponentRecorder? recorder = null;
            TaskCompletionSource? finish = null;
            TaskCompletionSource? firstAnswer = null;
            Task<RuntimeComponentResult>? installation = null;
            try
            {
                var owner = new NamedExtension("Tool");
                ExtensionGuard.SetPackage(owner, new LocalPackage { Name = "Test.Tool" });
                recorder = new ExtensionComponentRecorder(components, home)
                {
                    Schedule = start =>
                    {
                        Task task = start();
                        lock (pendingLock)
                            pending.Add(task);
                    }
                };
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                string oldDirectory = Path.Combine(home, "old");
                string currentDirectory = sameFolder ? oldDirectory : Path.Combine(home, "current");
                var old = new ScriptedComponent(
                    () => Task.FromResult<RuntimeComponentInfo?>(
                        oldFindsFiles && File.Exists(Path.Combine(oldDirectory, "installed.txt")) ? new("1.0", oldDirectory) : null),
                    install: async () =>
                    {
                        started.SetResult();
                        await finish.Task.ConfigureAwait(false);
                        if (!oldFindsFiles)
                            return;

                        Directory.CreateDirectory(oldDirectory);
                        File.WriteAllText(Path.Combine(oldDirectory, "installed.txt"), "x");
                    });
                RuntimeComponentInstaller oldInstaller = components.Register(old, owner);
                installation = oldInstaller.InstallAsync(reinstall: true, CancellationToken.None);
                await started.Task.WaitAsync(TestLimits.Hang);
                if (Interlocked.Increment(ref ready) == combinations.Count)
                    allReady.SetResult();
                await go.Task.WaitAsync(TestLimits.Hang);

                // Stop gives up waiting after three seconds. The installations ignore cancellation. Each of these waits holds
                // a thread of its own, as those of the pool are what the combinations need to go on.
                await Task.Factory.StartNew(() => components.Unregister(old), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);

                if (present)
                {
                    Directory.CreateDirectory(currentDirectory);
                    File.WriteAllText(Path.Combine(currentDirectory, "installed.txt"), "x");
                }

                int lookups = 0;
                var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                firstAnswer = firstGate;
                var current = new ScriptedComponent(
                    () =>
                    {
                        if (Interlocked.Increment(ref lookups) == 1)
                        {
                            firstEntered.SetResult();
                            return FirstLookupAsync();
                        }

                        return Task.FromResult<RuntimeComponentInfo?>(
                            File.Exists(Path.Combine(currentDirectory, "installed.txt"))
                                ? new("1.0", currentDirectory)
                                : null);
                    },
                    old.Id);

                int beforeRegistration;
                lock (pendingLock)
                    beforeRegistration = pending.Count;
                components.Register(current, owner);
                Task registrationLookup;
                lock (pendingLock)
                {
                    Assert.That(pending.Count, Is.EqualTo(beforeRegistration + 1), label);
                    registrationLookup = pending[^1];
                }

                await firstEntered.Task.WaitAsync(TestLimits.Hang);
                firstGate.SetResult();
                await registrationLookup.WaitAsync(TestLimits.Hang);

                finish.SetResult();
                RuntimeComponentResult result = await installation.WaitAsync(TestLimits.Hang);
                Task[] scheduled;
                lock (pendingLock)
                    scheduled = [.. pending];
                await Task.WhenAll(scheduled).WaitAsync(TestLimits.Hang);
                if (!result.IsInstalled)
                    return $"{label}: the installation did not finish installed";

                var records = components.Records.GetInstalled()
                    .Select(record => (record.Id, record.Name, record.PackageId, record.Directory))
                    .OrderBy(record => record.Id, StringComparer.Ordinal)
                    .ToArray();
                RuntimeComponentInfo? found = await current.FindInstalledAsync(CancellationToken.None).WaitAsync(TestLimits.Hang);
                (string Id, string Name, string PackageId, string Directory)[] expected =
                    found is { Origin: RuntimeComponentOrigin.Beutl, Directory: { } directory }
                        ? [(current.Id, current.DisplayName, "Test.Tool", Path.GetFullPath(directory))]
                        : [];
                string Recorded() => records.Length == 0
                    ? "nothing"
                    : string.Join(", ", records.Select(record => $"{record.Id} at {record.Directory}"));
                string Found() => expected.Length == 0
                    ? "nothing"
                    : string.Join(", ", expected.Select(record => $"{record.Id} at {record.Directory}"));
                if (!records.SequenceEqual(expected))
                    return $"{label}: recorded {Recorded()}, but the registered component finds {Found()}";
                return null;

                async Task<RuntimeComponentInfo?> FirstLookupAsync()
                {
                    await firstGate.Task.ConfigureAwait(false);
                    if (throws)
                        throw new IOException("Lookup failed.");
                    return present ? new("1.0", currentDirectory) : null;
                }
            }
            finally
            {
                finish?.TrySetResult();
                firstAnswer?.TrySetResult();
                if (installation is not null)
                    await installation.WaitAsync(TestLimits.Hang);
                Task[] remaining;
                lock (pendingLock)
                    remaining = [.. pending];
                await Task.WhenAll(remaining).WaitAsync(TestLimits.Hang);
                recorder?.Dispose();
                components.Dispose();
                Directory.Delete(home, recursive: true);
            }
        }
    }

    [Test]
    public async Task A_late_installation_without_a_replacement_keeps_the_folder()
    {
        var owner = new NamedExtension("Tool");
        ExtensionGuard.SetPackage(owner, new LocalPackage { Name = "Test.Tool" });
        var pending = new List<Task>();
        using var recorder = new ExtensionComponentRecorder(_components, _home) { Schedule = start => pending.Add(start()) };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string oldDirectory = Path.Combine(_home, "old");
        var old = new ScriptedComponent(
            () => Task.FromResult<RuntimeComponentInfo?>(finish.Task.IsCompleted ? new("1.0", oldDirectory) : null),
            install: () =>
            {
                started.SetResult();
                return finish.Task;
            });
        RuntimeComponentInstaller installer = _components.Register(old, owner);
        Task<RuntimeComponentResult> installation = installer.InstallAsync(reinstall: true, CancellationToken.None);
        RuntimeComponentResult result;
        try
        {
            await started.Task.WaitAsync(TestLimits.Hang);
            // Stop gives up waiting after three seconds. The installation ignores cancellation.
            _components.Unregister(old);
        }
        finally
        {
            finish.SetResult();
            result = await installation.WaitAsync(TestLimits.Hang);
            await Task.WhenAll(pending).WaitAsync(TestLimits.Hang);
        }

        Assert.That(result.IsInstalled, Is.True);
        Assert.That(_components.Records.GetInstalled().Select(record => record.Directory),
            Is.EqualTo(new[] { oldDirectory }));
    }

    private sealed class ScriptedComponent(Func<Task<RuntimeComponentInfo?>> find, string id = "tool",
        Func<Task>? install = null) : RuntimeComponent
    {
        public override string Id => id;

        public override string DisplayName => "Tool";

        public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken) => find();

        public override Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
            => install?.Invoke() ?? Task.CompletedTask;
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Registration_order_survives_background_work_starting_in_reverse(bool installed)
    {
        var owner = new NamedExtension("Tool");
        ExtensionGuard.SetPackage(owner, new LocalPackage { Name = "Test.Tool" });
        var work = new List<Func<Task>>();
        using var recorder = new ExtensionComponentRecorder(_components, _home) { Schedule = work.Add };
        var old = new FakeComponent(Path.Combine(_home, "old"), "tool");
        var current = new FakeComponent(Path.Combine(_home, "current"), "tool");
        if (!installed)
            old.Put();
        _components.Register(old, owner);
        _components.Unregister(old);
        RuntimeComponentInstaller installer = _components.Register(current, owner);
        if (installed)
            await installer.InstallAsync(reinstall: false, CancellationToken.None);

        // Start every callback before waiting for any of them. The old registration starts last.
        work.Reverse();
        await Task.WhenAll(work.Select(start => start())).WaitAsync(TestLimits.Hang);

        Assert.That(_components.Records.GetInstalled().Select(record => record.Directory),
            Is.EqualTo(installed ? new[] { current.Directory } : Array.Empty<string>()));
    }

    [AvaloniaTest]
    public async Task What_an_uninstalled_extension_left_can_be_removed()
    {
        var extension = new ToolExtension(Path.Combine(_home, "tool"));
        ExtensionGuard.SetPackage(extension, new LocalPackage { Name = "Test.Tool" });
        var context = new ExtensionContext(new Beutl.Editor.Services.EditorServiceRegistry().Add(() => _components));
        using var recorder = new ExtensionComponentRecorder(_components, _home);
        extension.Load(context);
        await _components.Find("tool")!.InstallAsync(reinstall: false, CancellationToken.None);
        await HeadlessTestHelpers.WaitUntilAsync(() => _components.Records.GetInstalled().Count == 1);
        bool isPackageInstalled = true;
        using var page = new ComponentsSettingsPageViewModel(_components, _ => isPackageInstalled);
        Assert.That(page.Sections.Value.Single().Title, Is.EqualTo(ComponentStrings.Extensions));
        Assert.That((await SingleRowAsync(page)).Display.Value.Detail, Does.StartWith("A tool · 1.0"), "The extension that uses it is named.");

        extension.Unload(context);
        await HeadlessTestHelpers.WaitUntilAsync(() => page.Sections.Value.Length == 0, message: "One that is only turned off needs it again.");
        isPackageInstalled = false;
        using var next = new ComponentsSettingsPageViewModel(_components, _ => isPackageInstalled);
        ComponentRowViewModel row = await SingleRowAsync(next);
        Assert.That((row.Installation.Name, row.Display.Value.State, row.Display.Value.Action, row.Display.Value.HasMenu),
            Is.EqualTo(("Tool", ComponentRowState.Unused, Strings.Delete, false)));

        row.Act();
        await HeadlessTestHelpers.WaitUntilAsync(() => next.Sections.Value.Length == 0);
        Assert.That(Directory.Exists(Path.Combine(_home, "tool")), Is.False);
        Assert.That(_components.Records.GetInstalled(), Is.Empty);
    }

    // Nothing says when its developer does not need it any more.
    [AvaloniaTest]
    public async Task What_an_extension_in_the_folder_of_its_developer_installs_is_not_remembered()
    {
        var extension = new ToolExtension(Path.Combine(_home, "tool"));
        ExtensionGuard.SetPackage(extension, new LocalPackage { Name = "Test.Tool", SideLoad = true });
        using var recorder = new ExtensionComponentRecorder(_components, _home);
        extension.Load(new ExtensionContext(new Beutl.Editor.Services.EditorServiceRegistry().Add(() => _components)));

        await _components.Find("tool")!.InstallAsync(reinstall: false, CancellationToken.None);
        // That of another would be remembered by now.
        await Task.Delay(100);

        Assert.That(_components.Records.GetInstalled(), Is.Empty);
    }

    // The settings would offer to delete it.
    [AvaloniaTest]
    public async Task The_home_itself_is_not_remembered_as_what_an_extension_installed()
    {
        var extension = new ToolExtension(_home);
        ExtensionGuard.SetPackage(extension, new LocalPackage { Name = "Test.Tool" });
        using var recorder = new ExtensionComponentRecorder(_components, _home + Path.DirectorySeparatorChar);
        extension.Load(new ExtensionContext(new Beutl.Editor.Services.EditorServiceRegistry().Add(() => _components)));

        await _components.Find("tool")!.InstallAsync(reinstall: false, CancellationToken.None);
        await Task.Delay(100);

        Assert.That(_components.Records.GetInstalled(), Is.Empty);
    }

    // Pictures of every state for BEUTL_HEADLESS_CAPTURE_DIR, and what holds of all of them.
    [AvaloniaTest]
    public async Task The_page_shows_every_state()
    {
        ThemeCaptureTests.UseCaptureTheme(ThemeVariant.Dark, BeutlDarkBorderTheme.AccentColor);
        var hold = new TaskCompletionSource();
        FakeComponent ffmpeg = Add("FFmpeg", ComponentStrings.FFmpeg_Purpose, 215 * Megabyte, "VideoClip", RuntimeComponentAutoInstall.AtStartup);
        FakeComponent cef = Add(ComponentStrings.Cef, ComponentStrings.Cef_Purpose, 336 * Megabyte, "Code");
        FakeComponent node = Add("Node.js", ComponentStrings.Node_Purpose, 129 * Megabyte, "Bot");
        FakeComponent tool = Add("yt-dlp", null, 124 * Megabyte, owner: new NamedExtension("yt-dlp Downloader"));
        FakeComponent voice = Add("VOICEVOX CORE", null, 1740 * Megabyte, owner: new NamedExtension("合成音声拡張"));
        Find(ffmpeg, "8.1.4");
        Find(cef, "156.0.35");
        Find(node, "26.15.0");
        Find(tool, "2026.11.30");
        Find(voice, "0.16.3");
        await CaptureAsync("1-installed");

        foreach (FakeComponent component in new[] { ffmpeg, cef, node, tool, voice })
        {
            component.Found = null;
            Directory.Delete(component.Directory, recursive: true);
        }

        ffmpeg.Release = new("8.1.4", 87 * Megabyte);
        cef.Release = new("156.0.35", 136 * Megabyte);
        node.Release = new(null, 41 * Megabyte);
        await CaptureAsync("2-missing");

        ffmpeg.Installing = (context, token) => HoldAsync(context, new(RuntimeComponentInstallStage.Downloading, 48 * Megabyte, 87 * Megabyte), token);
        cef.Installing = (context, token) => HoldAsync(context, new(RuntimeComponentInstallStage.Extracting), token);
        voice.Installing = (context, token) => HoldAsync(context, new(RuntimeComponentInstallStage.Downloading, 614 * Megabyte, 1740 * Megabyte), token);
        node.Installing = (_, _) => throw new RuntimeComponentException("No luck.") { Kind = RuntimeComponentFailureKind.Offline, Host = "api.nuget.org" };
        foreach (FakeComponent component in new[] { ffmpeg, cef, node, voice })
            _ = _components.Find(component.Id)!.InstallAsync(reinstall: false, CancellationToken.None);
        await HeadlessTestHelpers.WaitUntilAsync(() => _components.Installers.All(installer =>
            installer.Component == tool || installer.Status is { Progress.Stage: not RuntimeComponentInstallStage.Preparing } or { Failure: not null }));
        await CaptureAsync("3-busy");
        foreach (RuntimeComponentInstaller installer in _components.Installers)
            installer.Cancel();
        await HeadlessTestHelpers.WaitUntilAsync(() => _components.Installers.All(installer => !installer.Status.IsBusy));

        Find(ffmpeg, "8.1.3");
        ffmpeg.Release = new("8.1.4", 87 * Megabyte, IsUpdate: true);
        cef.Found = new("150.0.1", "/usr/lib/chromium", RuntimeComponentOrigin.External);
        Find(tool, "2026.10.1");
        tool.Release = new("2026.11.30", null, IsUpdate: true);
        Find(voice, "0.16.2");
        voice.Release = new("0.16.3", null, IsUpdate: true);
        await CaptureAsync("4-outdated");

        async Task HoldAsync(RuntimeComponentInstallContext context, RuntimeComponentProgress progress, CancellationToken token)
        {
            context.Report(progress);
            await hold.Task.WaitAsync(token);
        }

        void Find(FakeComponent component, string version)
        {
            WriteFile(component, component switch { _ when component == ffmpeg => 215, _ when component == cef => 336, _ when component == node => 129, _ when component == tool => 124, _ => 1740 });
            component.Found = new(version, component.Directory);
            component.Release = null;
        }

        async Task CaptureAsync(string name)
        {
            using ComponentsSettingsPageViewModel model = CreatePage();
            await RefreshedAsync(model);
            var page = new ComponentsSettingsPage { DataContext = model };
            var window = new Window { Content = page, Width = 760, Height = 620 };
            using var host = new ControlHost(window);
            HeadlessTestHelpers.Render(6);
            HeadlessCapture.SaveIfRequested(window, "ComponentsSettingsPage", name);
            foreach (Control control in page.GetVisualDescendants().OfType<Control>()
                         .Where(control => control is Button or TextBlock or ProgressBar && control.IsEffectivelyVisible))
            {
                Rect bounds = new(control.TranslatePoint(default, page)!.Value, control.Bounds.Size);
                Assert.That(bounds.Right, Is.LessThanOrEqualTo(page.Bounds.Width), $"{name}: {control} sticks out of the page.");
            }
        }
    }

    private ComponentsSettingsPageViewModel CreatePage(RuntimeComponentNotifier? notifier = null) => new(_components, _ => false, notifier);

    private FakeComponent Add(string name, string? purpose = null, long size = 0, string icon = "PuzzlePiece",
        RuntimeComponentAutoInstall when = RuntimeComponentAutoInstall.WhenNeeded, Extension? owner = null)
    {
        var component = new FakeComponent(Path.Combine(_home, name), name) { Name = name, For = purpose, Icon = icon, When = when };
        if (size > 0)
            WriteFile(component, size / Megabyte);
        _components.Register(component, owner);
        return component;
    }

    // Takes no room on a disk that knows sparse files.
    private static void WriteFile(FakeComponent component, long megabytes)
    {
        Directory.CreateDirectory(component.Directory);
        using FileStream file = File.Create(component.FilePath);
        file.SetLength(megabytes * Megabyte);
    }

    private static async Task<ComponentRowViewModel> SingleRowAsync(ComponentsSettingsPageViewModel page)
    {
        await RefreshedAsync(page);
        return page.Sections.Value.Single().Rows.Single();
    }

    private static Task RefreshedAsync(ComponentsSettingsPageViewModel page)
        => Task.WhenAll(page.Sections.Value.SelectMany(section => section.Rows).Select(row => row.Refreshing));

    private sealed class ToolExtension(string directory) : RuntimeComponentExtension
    {
        public override string DisplayName => "A tool";

        public override RuntimeComponent GetComponent() => new FakeComponent(directory, "tool") { Name = "Tool" };
    }

    private sealed class NamedExtension(string name) : Extension
    {
        public override string DisplayName => name;
    }
}
