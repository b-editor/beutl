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
            await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.That(calls, Is.EqualTo(4));
        Assert.That(_components.Records.GetInstalled().Select(r => r.Id),
            Is.EquivalentTo(installed ? new[] { "tool", "TOOL" } : new[] { "TOOL" }));
    }

    private sealed class ScriptedComponent(Func<Task<RuntimeComponentInfo?>> find) : RuntimeComponent
    {
        public override string Id => "tool";

        public override string DisplayName => "Tool";

        public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken) => find();

        public override Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
            => Task.CompletedTask;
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
        await Task.WhenAll(work.Select(start => start())).WaitAsync(TimeSpan.FromSeconds(10));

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
