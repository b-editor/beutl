using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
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

    private ComponentsSettingsPageViewModel CreatePage(RuntimeComponentNotifier? notifier = null) => new(_components, notifier);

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

    private sealed class NamedExtension(string name) : Extension
    {
        public override string DisplayName => name;
    }
}
