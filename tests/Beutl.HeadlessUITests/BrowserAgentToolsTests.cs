using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Browser;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Configuration;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Components.WebBrowserTab.Views;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.ViewModels.SettingsPages;
using Dock.Model.Core;
using ModelContextProtocol.Client;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

// An agent operating a browser tab: what the tab asks the user and shows, and the browser tools called over the
// editor's MCP endpoint. The page here answers from a script; the real engines run in NativeBrowserFrameTests.
[TestFixture]
public sealed class BrowserAgentToolsTests
{
    private static readonly Uri s_page = new("https://sounds.example/library");

    [SetUp]
    public void SetUp() => BrowserAgentPermissions.Reset();

    [TearDown]
    public void TearDown() => BrowserAgentPermissions.Reset();

    [AvaloniaTest]
    [TestCase(360, false)]
    [TestCase(640, true)]
    public async Task The_tab_asks_once_for_every_site_and_shows_that_an_agent_is_at_work(int width, bool light)
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        string profilePath = Path.Combine(root.Path, "profile.json");
        var profile = new BrowserProfile(profilePath);
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), s_page, profile);
        using var view = CreateView(vm, _ => "{}");
        var window = new Window
        {
            Content = view,
            Width = width,
            Height = 420,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            vm.CompleteNavigation(s_page, true, false, false);
            Grid panel = view.FindControl<Grid>("AgentPanel")!;
            TextBlock status = view.FindControl<TextBlock>("AgentStatusText")!;
            WrapPanel answers = view.FindControl<WrapPanel>("AgentAnswerButtons")!;
            Assert.That(panel.IsVisible, Is.False);

            int shown = 0;
            IDisposable? Shown()
            {
                shown++;
                return null;
            }
            Task<BrowserTabAgentOperation> read = vm.Agent.AcquireAsync(
                BrowserAgentAccess.Read,
                null,
                false,
                () => { },
                Shown,
                default
            );
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(panel.IsVisible, Is.True);
                Assert.That(status.Text, Is.EqualTo(Strings.BrowserAgentAllow));
                Assert.That(answers.IsVisible, Is.True);
                Assert.That(view.FindControl<Button>("AgentStopButton")!.IsVisible, Is.False);
                Assert.That(view.FindControl<TextBlock>("AgentDetailText")!.IsVisible, Is.True);
                // The question is put in front of the user.
                Assert.That(shown, Is.EqualTo(1));
                Assert.That(read.IsCompleted, Is.False);
            });
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserAgentToolsTests), $"ask-{width}-{light}");

            Click(view, "AgentAllowAlwaysButton");
            using (await read)
            {
                HeadlessTestHelpers.Render();
                Assert.Multiple(() =>
                {
                    Assert.That(panel.IsVisible, Is.True);
                    Assert.That(status.Text, Is.EqualTo(Strings.BrowserAgentOperating));
                    Assert.That(answers.IsVisible, Is.False);
                    Assert.That(view.FindControl<Button>("AgentStopButton")!.IsVisible, Is.True);
                    Assert.That(vm.Agent.IsActive.Value, Is.True);
                });
                HeadlessCapture.SaveIfRequested(window, nameof(BrowserAgentToolsTests), $"operating-{width}-{light}");
            }

            // No other question follows: not for acting, and not for another site.
            using (await vm.Agent.AcquireAsync(BrowserAgentAccess.Act, null, false, () => { }, Shown, default))
                Assert.That(vm.Agent.IsAsking.Value, Is.False);
            BrowserTabAgentOperation held = await vm.Agent.AcquireAsync(
                BrowserAgentAccess.Read,
                new Uri("https://other.example/"),
                true,
                () => { },
                Shown,
                default
            );
            Assert.Multiple(() =>
            {
                Assert.That(shown, Is.EqualTo(1));
                Assert.That(held.Host, Is.EqualTo("other.example"));
                // Always is kept for the next run of Beutl too.
                Assert.That(new BrowserProfile(profilePath).AgentsAllowed, Is.True);
            });

            // Stop ends the call that holds the tab. Until the user answers again nothing is allowed, saved or not.
            Click(view, "AgentStopButton");
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(held.Stopped.IsCancellationRequested, Is.True);
                Assert.That(panel.IsVisible, Is.False);
                Assert.That(BrowserAgentPermissions.IsAllowed(profile), Is.False);
                Assert.That(profile.AgentsAllowed, Is.True);
            });
            held.Dispose();

            Task<BrowserTabAgentOperation> refused = vm.Agent.AcquireAsync(
                BrowserAgentAccess.Read,
                null,
                false,
                () => { },
                Shown,
                default
            );
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            Click(view, "AgentDenyButton");
            BrowserAgentException denied = (
                await Assert.ThrowsAsync<BrowserAgentException>(async () => await refused)
            )!;
            Assert.Multiple(() =>
            {
                Assert.That(denied.Refusal, Is.EqualTo(BrowserAgentRefusal.Denied));
                // Nothing was done in the tab, so it stops saying that an agent operates it.
                Assert.That(panel.IsVisible, Is.False);
                Assert.That(BrowserAgentPermissions.IsAllowed(profile), Is.False);
            });

            // An answer lifts the stop, and what was saved counts again.
            Task<BrowserTabAgentOperation> again = vm.Agent.AcquireAsync(
                BrowserAgentAccess.Read,
                null,
                false,
                () => { },
                Shown,
                default
            );
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            Click(view, "AgentAllowOnceButton");
            (await again).Dispose();
            BrowserAgentPermissions.Reset();
            Assert.That(BrowserAgentPermissions.IsAllowed(profile), Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Tabs_that_wait_together_show_one_question()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        var profile = new BrowserProfile(Path.Combine(root.Path, "profile.json"));
        using var first = new WebBrowserTabViewModel(new BrowserEditorContext(), s_page, profile);
        using var second = new WebBrowserTabViewModel(
            new BrowserEditorContext(),
            new Uri("https://other.example/"),
            profile
        );
        using var firstView = CreateView(first, _ => "{}");
        using var secondView = CreateView(second, _ => "{}");

        Task<BrowserTabAgentOperation> one = first.Agent.AcquireAsync(
            BrowserAgentAccess.Read,
            s_page,
            true,
            () => { },
            () => null,
            default
        );
        await HeadlessTestHelpers.WaitUntilAsync(() => first.Agent.IsAsking.Value);
        Task<BrowserTabAgentOperation> two = second.Agent.AcquireAsync(
            BrowserAgentAccess.Read,
            s_page,
            true,
            () => { },
            () => null,
            default
        );
        HeadlessTestHelpers.Settle();
        Assert.That(second.Agent.IsAsking.Value, Is.False);
        Assert.That(two.IsCompleted, Is.False);

        first.Agent.Answer(BrowserAgentAnswer.Once);
        (await one).Dispose();
        (await two).Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(second.Agent.IsAsking.Value, Is.False);
            // Once is not saved.
            Assert.That(profile.AgentsAllowed, Is.False);
        });
    }

    [AvaloniaTest]
    public void The_browser_settings_turn_the_permission_on_and_off()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        string path = Path.Combine(root.Path, "profile.json");
        var profile = new BrowserProfile(path);
        using var settings = new BrowserSettingsPageViewModel(profile, () => null);
        Assert.That(settings.AgentsAllowed.Value, Is.False);

        // An answer in the tab shows in the settings.
        BrowserAgentPermissions.Allow(profile, always: true);
        Assert.That(settings.AgentsAllowed.Value, Is.True);

        // Off takes back what was allowed once as well.
        BrowserAgentPermissions.Allow(profile, always: false);
        settings.AgentsAllowed.Value = false;
        Assert.That(settings.AgentsAllowed.Value, Is.False);

        // Allowed once alone, the switch is on as well, or it could not be turned off.
        BrowserAgentPermissions.Allow(profile, always: false);
        Assert.That(settings.AgentsAllowed.Value, Is.True);
        settings.AgentsAllowed.Value = false;
        Assert.Multiple(() =>
        {
            Assert.That(BrowserAgentPermissions.IsAllowed(profile), Is.False);
            // A profile that allows nothing is written as it was before the browser tools.
            Assert.That(File.ReadAllText(path), Does.Not.Contain("AgentsAllowed"));
        });

        // On is the user's word after a stop.
        BrowserAgentPermissions.Suspend();
        settings.AgentsAllowed.Value = true;
        Assert.Multiple(() =>
        {
            Assert.That(BrowserAgentPermissions.IsAllowed(profile), Is.True);
            Assert.That(new BrowserProfile(path).AgentsAllowed, Is.True);
        });
    }

    [AvaloniaTest]
    public void The_browser_settings_take_back_a_permission_when_the_profile_cannot_be_saved()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        string file = Path.Combine(root.Path, "file");
        File.WriteAllText(file, "");
        var profile = new BrowserProfile(Path.Combine(file, "profile.json"));
        using var settings = new BrowserSettingsPageViewModel(profile, () => null);
        BrowserAgentPermissions.Allow(profile, always: false);
        Assert.That(settings.AgentsAllowed.Value, Is.True);

        settings.AgentsAllowed.Value = false;

        Assert.Multiple(() =>
        {
            Assert.That(BrowserAgentPermissions.IsAllowed(profile), Is.False);
            Assert.That(settings.AgentsAllowed.Value, Is.False);
            Assert.That(settings.Feedback.Value, Is.Not.Null);
        });
    }

    [AvaloniaTest]
    public async Task A_blank_tab_needs_no_permission_and_a_closed_tab_refuses()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(),
            WebBrowserTabViewModel.BlankPage,
            new BrowserProfile(Path.Combine(root.Path, "profile.json"))
        );
        using var view = CreateView(vm, _ => "{}");
        var window = new Window
        {
            Content = view,
            Width = 400,
            Height = 300,
        };
        try
        {
            window.Show();
            using (
                BrowserTabAgentOperation blank = await vm.Agent.AcquireAsync(
                    BrowserAgentAccess.Read,
                    null,
                    false,
                    () => { },
                    () => null,
                    default
                )
            )
            {
                Assert.That(vm.Agent.IsAsking.Value, Is.False);
                Assert.That(blank.Host, Is.Empty);
            }

            // Nothing can be acted on in a tab with no page.
            BrowserAgentException refused = await Assert.ThrowsAsync<BrowserAgentException>(async () =>
                await vm.Agent.AcquireAsync(BrowserAgentAccess.Act, null, false, () => { }, () => null, default)
            );
            Assert.That(refused.Refusal, Is.EqualTo(BrowserAgentRefusal.Unavailable));

            // The tab moves on while the user answers. The call stays with the site it was made for.
            vm.CompleteNavigation(s_page, true, false, false);
            Task<BrowserTabAgentOperation> asked = vm.Agent.AcquireAsync(
                BrowserAgentAccess.Act,
                null,
                false,
                () => { },
                () => null,
                default
            );
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            vm.CompleteNavigation(new Uri("https://elsewhere.example/"), true, false, false);
            vm.Agent.Answer(BrowserAgentAnswer.Once);
            using (BrowserTabAgentOperation bound = await asked)
                Assert.That(bound.Host, Is.EqualTo("sounds.example"));
            BrowserAgentPermissions.Reset();

            // Stop right after an answer, before the call goes on, wins: the answer allows nothing.
            Task<BrowserTabAgentOperation> answered = vm.Agent.AcquireAsync(
                BrowserAgentAccess.Read,
                null,
                false,
                () => { },
                () => null,
                default
            );
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            vm.Agent.Answer(BrowserAgentAnswer.Always);
            vm.Agent.Stop();
            BrowserAgentException halted = (
                await Assert.ThrowsAsync<BrowserAgentException>(async () => await answered)
            )!;
            Assert.That(halted.Refusal, Is.EqualTo(BrowserAgentRefusal.Stopped));
            Assert.That(vm.Profile.AgentsAllowed, Is.False);

            // A call that waits for the user ends when the tab closes.
            Task<BrowserTabAgentOperation> waiting = vm.Agent.AcquireAsync(
                BrowserAgentAccess.Read,
                null,
                false,
                () => { },
                () => null,
                default
            );
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            vm.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await waiting);
            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, () => null, default)
            );
        }
        finally
        {
            window.Close();
        }
    }

    // The page script compares the site with location.hostname, so both must write it the same way.
    [TestCase("https://Sounds.Example:8080/a", "sounds.example")]
    [TestCase("http://[::1]:8080/", "[::1]")]
    [TestCase("http://127.0.0.1/", "127.0.0.1")]
    [TestCase("https://bücher.example/", "xn--bcher-kva.example")]
    [TestCase("about:blank", "")]
    public void A_site_is_named_as_its_pages_name_it(string address, string host) =>
        Assert.That(BrowserTabAgent.HostOf(new Uri(address)), Is.EqualTo(host));

    [AvaloniaTest]
    public async Task Stop_ends_a_wait_that_asks_the_page_nothing()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(),
            s_page,
            new BrowserProfile(Path.Combine(root.Path, "profile.json"))
        );
        using var view = CreateView(vm, _ => "{}");
        var window = new Window
        {
            Content = view,
            Width = 400,
            Height = 300,
        };
        try
        {
            window.Show();
            vm.CompleteNavigation(s_page, true, false, false);
            BrowserAgentPermissions.Allow(vm.Profile, always: false);
            await using var page = new EditorBrowserPage(
                vm,
                await vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, () => null, default),
                () => new BrowserTabInfo(vm.Agent.Id, vm.CurrentUri.AbsoluteUri, null, false, true),
                () => null
            );

            Task waiting = page.DelayAsync(TimeSpan.FromMinutes(1), default).AsTask();
            HeadlessTestHelpers.Settle();
            Assert.That(waiting.IsCompleted, Is.False);
            Click(view, "AgentStopButton");

            ReconcileException stopped = (
                await Assert.ThrowsAsync<ReconcileException>(async () =>
                    await waiting.WaitAsync(TimeSpan.FromSeconds(10))
                )
            )!;
            Assert.That(stopped.Error.Code, Is.EqualTo(ErrorCode.BrowserPermissionDenied));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task A_web_view_that_gives_no_picture_is_reported()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(),
            s_page,
            new BrowserProfile(Path.Combine(root.Path, "profile.json"))
        );
        using var view = CreateView(vm, _ => "{}");
        var window = new Window
        {
            Content = view,
            Width = 400,
            Height = 300,
        };
        try
        {
            window.Show();
            vm.CompleteNavigation(s_page, true, false, false);
            BrowserAgentPermissions.Allow(vm.Profile, always: false);
            await using var page = new EditorBrowserPage(
                vm,
                await vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, () => null, default),
                () => new BrowserTabInfo(vm.Agent.Id, vm.CurrentUri.AbsoluteUri, null, false, true),
                () => null
            );

            // The headless platform has no engine to ask.
            ReconcileException none = (
                await Assert.ThrowsAsync<ReconcileException>(async () => await page.CaptureAsync(default))
            )!;
            Assert.That(none.Error.Code, Is.EqualTo(ErrorCode.BrowserUnavailable));

            view.PageCapturer = () => Task.FromResult<byte[]>([1, 2]);
            Assert.That(await page.CaptureAsync(default), Is.EqualTo(new byte[] { 1, 2 }));

            // One that never answers does not outlast Stop.
            view.PageCapturer = () => new TaskCompletionSource<byte[]>().Task;
            Task waiting = page.CaptureAsync(default).AsTask();
            HeadlessTestHelpers.Settle();
            Click(view, "AgentStopButton");
            ReconcileException stopped = (
                await Assert.ThrowsAsync<ReconcileException>(async () =>
                    await waiting.WaitAsync(TimeSpan.FromSeconds(5))
                )
            )!;
            Assert.That(stopped.Error.Code, Is.EqualTo(ErrorCode.BrowserPermissionDenied));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(360, false)]
    [TestCase(640, true)]
    public async Task Files_that_are_no_media_of_the_project_are_asked_about_each_time(int width, bool light)
    {
        using var root = new TemporaryDirectory();
        string projectDirectory = Path.Combine(root.Path, "Trailer");
        Directory.CreateDirectory(Path.Combine(projectDirectory, "resources"));
        string own = Path.Combine(projectDirectory, "resources", "own.png");
        string outside = Path.Combine(root.Path, "passwords.txt");
        File.WriteAllText(own, "own");
        File.WriteAllText(outside, "secret");
        var project = new Project { Uri = new Uri(Path.Combine(projectDirectory, "project.bep")) };
        var scene = new Scene { Uri = new Uri(Path.Combine(projectDirectory, "scene.scene")) };
        project.Items.Add(scene);
        using var vm = new WebBrowserTabViewModel(
            new BrowserEditorContext(scene),
            s_page,
            new BrowserProfile(Path.Combine(root.Path, "profile.json"))
        );
        using var view = CreateView(vm, _ => "{}");
        var window = new Window
        {
            Content = view,
            Width = width,
            Height = 420,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
        };
        int shown = 0;
        try
        {
            window.Show();
            vm.CompleteNavigation(s_page, true, false, false);
            BrowserAgentPermissions.Allow(vm.Profile, always: false);
            await using var page = new EditorBrowserPage(
                vm,
                await vm.Agent.AcquireAsync(BrowserAgentAccess.Act, null, false, () => { }, () => null, default),
                () => new BrowserTabInfo(vm.Agent.Id, vm.CurrentUri.AbsoluteUri, null, false, true),
                () =>
                {
                    shown++;
                    return null;
                }
            );
            Task<IReadOnlyList<BrowserUpload>> OpenAsync(params string[] paths) =>
                page.OpenUploadsAsync(paths, "clips.example", 1000, default).AsTask();

            // The project's own files go without a question.
            using (BrowserUpload upload = (await OpenAsync(own)).Single())
            using (var reader = new StreamReader(upload.Content))
            {
                Assert.That(upload.Name, Is.EqualTo("own.png"));
                Assert.That(reader.ReadToEnd(), Is.EqualTo("own"));
            }

            Assert.That(shown, Is.Zero);

            // All of the others are named, however many there are, and none can pass for two or for another.
            string[] many = Enumerable.Range(1, 12).Select(i => Path.Combine(root.Path, $"holiday {i}.jpg")).ToArray();
            foreach (string file in many)
                File.WriteAllText(file, "x");
            string odd = Path.Combine(root.Path, "a\u202Egpj.b");
            File.WriteAllText(odd, "x");
            Task<IReadOnlyList<BrowserUpload>> asking = OpenAsync([own, .. many, odd, outside]);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(shown, Is.EqualTo(1));
                Assert.That(view.FindControl<TextBlock>("AgentStatusText")!.Text, Does.Contain("clips.example"));
                Assert.That(
                    view.FindControl<TextBlock>("AgentDetailText")!.Text,
                    Does.Contain("passwords.txt").And.Contain("holiday 7.jpg").And.Not.Contain("own.png")
                );
                Assert.That(view.FindControl<TextBlock>("AgentDetailText")!.Text!.Contains('\u202E'), Is.False);
                Assert.That(view.FindControl<Button>("AgentAllowAlwaysButton")!.IsVisible, Is.False);
                Assert.That(view.FindControl<Button>("AgentAllowOnceButton")!.IsVisible, Is.False);
                Assert.That(asking.IsCompleted, Is.False);
            });
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserAgentToolsTests), $"upload-{width}-{light}");
            Click(view, "AgentSendFilesButton");
            foreach (BrowserUpload upload in await asking)
                upload.Dispose();
            Assert.That(view.FindControl<Button>("AgentSendFilesButton")!.IsVisible, Is.False);

            // The answer was for those files, that time. A refusal leaves the browser allowed.
            asking = OpenAsync(outside);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            Click(view, "AgentDenyButton");
            ReconcileException denied = (await Assert.ThrowsAsync<ReconcileException>(async () => await asking))!;
            Assert.That(denied.Error.Code, Is.EqualTo(ErrorCode.BrowserPermissionDenied));
            Assert.That(BrowserAgentPermissions.IsAllowed(vm.Profile), Is.True);

            foreach (string[] refused in new[] { new[] { Path.Combine(root.Path, "missing") }, [root.Path] })
                Assert.That(
                    (await Assert.ThrowsAsync<ReconcileException>(async () => await OpenAsync(refused)))!.Error.Code,
                    Is.EqualTo(ErrorCode.ValidationRejected)
                );
            File.WriteAllBytes(own, new byte[1001]);
            Assert.That(
                (await Assert.ThrowsAsync<ReconcileException>(async () => await OpenAsync(own)))!.Error.Code,
                Is.EqualTo(ErrorCode.ValidationRejected)
            );

            // A link in the project leads outside of it.
            if (!OperatingSystem.IsWindows())
            {
                string link = Path.Combine(projectDirectory, "resources", "link.png");
                File.CreateSymbolicLink(link, outside);
                asking = OpenAsync(link);
                await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
                Assert.That(view.FindControl<TextBlock>("AgentDetailText")!.Text, Does.Contain("passwords.txt"));
                vm.Agent.Stop();
                Assert.That(
                    (await Assert.ThrowsAsync<ReconcileException>(async () => await asking))!.Error.Code,
                    Is.EqualTo(ErrorCode.BrowserPermissionDenied)
                );
            }
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    public void Only_media_in_the_projects_resources_goes_without_a_question()
    {
        string project = FilePathComparison.ResolveCanonicalPath(
            Path.Combine(Path.GetTempPath(), "beutl-test-project")
        );
        string At(params string[] parts) => Path.Combine([project, .. parts]);
        Assert.Multiple(() =>
        {
            Assert.That(BrowserAgentUpload.IsProjectMedia(At("resources", "a", "b.PNG"), project), Is.True);
            Assert.That(BrowserAgentUpload.IsProjectMedia(At("resources", "id_rsa"), project), Is.False);
            Assert.That(BrowserAgentUpload.IsProjectMedia(At("resources", ".hidden", "b.png"), project), Is.False);
            Assert.That(BrowserAgentUpload.IsProjectMedia(At("b.png"), project), Is.False);
            Assert.That(BrowserAgentUpload.IsProjectMedia(At("..", "resources", "b.png"), project), Is.False);
            Assert.That(
                BrowserAgentUpload.IsProjectMedia(project + "-other" + Path.DirectorySeparatorChar + "b.png", project),
                Is.False
            );
            Assert.That(BrowserAgentUpload.IsProjectMedia(At("resources", "b.png"), null), Is.False);
        });
    }

    [AvaloniaTest]
    public async Task The_browser_tools_drive_a_tab_of_the_open_scene_over_mcp()
    {
        await TestReset.ResetShellAsync();
        string directory = Path.Combine(
            BeutlHomeIsolation.CurrentHome!,
            "browser-tools-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        Project project = (
            await TestShell.Project.CreateProject(640, 360, new Rational(30), 44100, "Browser", directory)
        )!;
        Scene scene = project.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;

        await using var host = new AgentHostEndpoint(TestShell.Project, TestShell.Editor, new AiAgentConfig());
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        IList<McpClientTool> tools = await client.ListToolsAsync();
        string[] expected =
        [
            "list_browser_tabs",
            "open_browser_tab",
            "close_browser_tab",
            "browser_navigate",
            "browser_read_page",
            "browser_find",
            "browser_click",
            "browser_hover",
            "browser_type",
            "browser_press_key",
            "browser_scroll",
            "browser_evaluate",
            "browser_wait_for",
            "browser_handle_dialog",
            "browser_download",
            "browser_screenshot",
            "browser_network_requests",
            "browser_upload_file",
            "browser_fill_form",
            "browser_console_messages",
        ];
        Assert.Multiple(() =>
        {
            Assert.That(tools.Select(tool => tool.Name), Is.SupersetOf(expected));
            foreach (McpClientTool tool in tools.Where(tool => expected.Contains(tool.Name)))
            {
                Assert.That(
                    tool.JsonSchema.GetProperty("properties").TryGetProperty("instanceId", out _),
                    Is.True,
                    tool.Name
                );
                Assert.That(
                    tool.ProtocolTool.Annotations?.ReadOnlyHint ?? false,
                    Is.EqualTo(
                        tool.Name
                            is "list_browser_tabs"
                                or "browser_read_page"
                                or "browser_find"
                                or "browser_wait_for"
                                or "browser_screenshot"
                                or "browser_network_requests"
                                or "browser_console_messages"
                    ),
                    tool.Name
                );
            }
        });

        // Each member of a field says what it is for.
        JsonElement field = tools
            .Single(tool => tool.Name == "browser_fill_form")
            .JsonSchema.GetProperty("properties")
            .GetProperty("fields")
            .GetProperty("items");
        Assert.That(
            field.GetProperty("properties").EnumerateObject().Select(member => member.Name),
            Is.EquivalentTo(new[] { "ref", "text", "options", "checked" })
        );
        Assert.That(
            field
                .GetProperty("properties")
                .EnumerateObject()
                .All(member => member.Value.TryGetProperty("description", out _)),
            Is.True,
            field.ToString()
        );
        Assert.That(
            field.GetProperty("required").EnumerateArray().Select(name => name.GetString()),
            Is.EqualTo(new[] { "ref" })
        );

        // With no tab, a page tool says how to get one.
        AssertError(await client.CallToolAsync("browser_read_page"), ErrorCode.BrowserUnavailable);

        // The tab opens behind the one in front, which stays there. An agent's own tab is often that one.
        var tabsBefore = editor.DockHost.Factory.EnumerateTools().ToArray();
        JsonObject opened = Success(await client.CallToolAsync("open_browser_tab"));
        string tabId = opened["tabId"]!.GetValue<string>();
        BeutlToolDockable dockable = editor.DockHost.Factory.EnumerateTools().Except(tabsBefore).Single();
        var dock = (IDock)dockable.Owner!;
        IDockable front = dock.ActiveDockable!;
        Assert.That(front, Is.Not.SameAs(dockable));
        WebBrowserTabViewModel vm = editor
            .DockHost.Factory.EnumerateTools()
            .Select(tool => tool.ToolContext)
            .OfType<WebBrowserTabViewModel>()
            .Single();
        Assert.Multiple(() =>
        {
            Assert.That(vm.Agent.Id, Is.EqualTo(tabId));
            Assert.That(opened["url"]!.GetValue<string>(), Is.EqualTo("about:blank"));
            Assert.That(opened["sceneId"]!.GetValue<string>(), Is.EqualTo(scene.Id.Value.ToString()));
        });

        // The dock makes a tab's view once a window shows it; this view stands in for it, with a page that answers.
        var scripts = new List<string>();
        using var view = CreateView(vm, script =>
        {
            scripts.Add(script);
            return JsonSerializer.Serialize(
                new JsonObject
                {
                    ["page"] = new JsonObject
                    {
                        ["url"] = s_page.AbsoluteUri,
                        ["title"] = "Library",
                        ["readyState"] = "complete",
                        ["scrollX"] = 0,
                        ["scrollY"] = 0,
                        ["viewportWidth"] = 800,
                        ["viewportHeight"] = 600,
                        ["pageWidth"] = 800,
                        ["pageHeight"] = 600,
                    },
                    ["content"] = "link \"Rain\" [e1]",
                    ["cursor"] = 0,
                    ["nextCursor"] = null,
                    ["totalLines"] = 1,
                    ["truncated"] = false,
                    ["element"] = "link \"Rain\" [e1]",
                    ["obscuredBy"] = null,
                }.ToJsonString()
            );
        });
        var window = new Window
        {
            Content = view,
            Width = 480,
            Height = 360,
        };
        try
        {
            window.Show();
            var address = new Uri(s_page, "?q=private");
            vm.CompleteNavigation(address, true, false, false);
            vm.SetPageTitle(address, "Private search");

            // Until the user lets agents use the browser, the listing names only the site.
            JsonNode hidden = Success(await client.CallToolAsync("list_browser_tabs"))["tabs"]!.AsArray().Single()!;
            Assert.Multiple(() =>
            {
                Assert.That(hidden["url"]!.GetValue<string>(), Is.EqualTo("https://sounds.example"));
                Assert.That(hidden["title"], Is.Null);
            });

            // The call waits for the user, who answers in the tab.
            Task<ModelContextProtocol.Protocol.CallToolResult> reading = client
                .CallToolAsync("browser_read_page")
                .AsTask();
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            Assert.That(scripts, Is.Empty);
            // The question comes to the front, and what was there comes back with the answer.
            Assert.That(dock.ActiveDockable, Is.SameAs(dockable));
            Click(view, "AgentAllowOnceButton");
            JsonObject read = Success(await reading);
            Assert.That(dock.ActiveDockable, Is.SameAs(front));
            Assert.Multiple(() =>
            {
                Assert.That(read["content"]!.GetValue<string>(), Is.EqualTo("link \"Rain\" [e1]"));
                Assert.That(read["page"]!["tabId"]!.GetValue<string>(), Is.EqualTo(tabId));
                Assert.That(read["page"]!["title"]!.GetValue<string>(), Is.EqualTo("Library"));
                Assert.That(read["notice"]!.GetValue<string>(), Does.Contain("untrusted"));
                // The page script runs on the site of the call only.
                Assert.That(scripts.Single(), Does.EndWith(",null,\"sounds.example\")"));
            });

            JsonObject listed = Success(await client.CallToolAsync("list_browser_tabs"));
            Assert.That(
                listed["tabs"]!.AsArray().Select(tab => tab!["url"]!.GetValue<string>()),
                Is.EqualTo(new[] { address.AbsoluteUri })
            );

            // A tab the page opens while the agent holds this one stays behind as well.
            using (await vm.Agent.AcquireAsync(BrowserAgentAccess.Act, null, false, () => { }, () => null, default))
                Assert.That(vm.TryOpenNewTab(new Uri("https://popup.example/")), Is.True);
            WebBrowserTabViewModel popup = editor
                .DockHost.Factory.EnumerateTools()
                .Select(tool => tool.ToolContext)
                .OfType<WebBrowserTabViewModel>()
                .Single(tab => !ReferenceEquals(tab, vm));
            Assert.That(dock.ActiveDockable, Is.SameAs(front));
            editor.CloseToolTab(popup);

            // The user has gone to another scene. The question brings the tab's own scene back, or they would not see it.
            Scene second = ProjectOperations.AddScene(
                project,
                new SceneCreateOptions(640, 360, TimeSpan.Zero, TimeSpan.FromSeconds(5), "Second")
            );
            ProjectOperations.Save(project);
            TestShell.Editor.ActivateTabItem(second);
            HeadlessTestHelpers.Settle();
            Assert.That(TestShell.Editor.SelectedTabItem.Value!.Context.Value, Is.Not.SameAs(editor));

            // After a stop the agent has to ask again. A refusal lets nothing reach the page.
            vm.Agent.Stop();
            Task<ModelContextProtocol.Protocol.CallToolResult> clicking = client
                .CallToolAsync("browser_click", new Dictionary<string, object?> { ["ref"] = "e1", ["tabId"] = tabId })
                .AsTask();
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            Assert.That(TestShell.Editor.SelectedTabItem.Value!.Context.Value, Is.SameAs(editor));
            Click(view, "AgentDenyButton");
            AssertError(await clicking, ErrorCode.BrowserPermissionDenied);
            Assert.That(scripts, Has.Count.EqualTo(1));
            Assert.That(TestShell.Editor.SelectedTabItem.Value!.Context.Value, Is.Not.SameAs(editor));
            TestShell.Editor.ActivateTabItem(editor.Scene);
            HeadlessTestHelpers.Settle();

            // A tab the user does not let the agent open is closed again, and the one used last stays the default.
            Task<ModelContextProtocol.Protocol.CallToolResult> opening = client
                .CallToolAsync(
                    "open_browser_tab",
                    new Dictionary<string, object?> { ["url"] = "https://refused.example/" }
                )
                .AsTask();
            WebBrowserTabViewModel[] Tabs() =>
                editor
                    .DockHost.Factory.EnumerateTools()
                    .Select(tool => tool.ToolContext)
                    .OfType<WebBrowserTabViewModel>()
                    .ToArray();
            await HeadlessTestHelpers.WaitUntilAsync(() => Tabs().Length == 2);
            WebBrowserTabViewModel refused = Tabs().Single(tab => !ReferenceEquals(tab, vm));
            using var refusedView = CreateView(refused, _ => null);
            await HeadlessTestHelpers.WaitUntilAsync(() => refused.Agent.IsAsking.Value);
            refused.Agent.Answer(BrowserAgentAnswer.Deny);
            AssertError(await opening, ErrorCode.BrowserPermissionDenied);
            Assert.That(Tabs(), Is.EqualTo(new[] { vm }));
            Task<ModelContextProtocol.Protocol.CallToolResult> rereading = client
                .CallToolAsync("browser_read_page")
                .AsTask();
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            vm.Agent.Answer(BrowserAgentAnswer.Once);
            Assert.That(Success(await rereading)["page"]!["tabId"]!.GetValue<string>(), Is.EqualTo(tabId));

            JsonObject closed = Success(
                await client.CallToolAsync("close_browser_tab", new Dictionary<string, object?> { ["tabId"] = tabId })
            );
            Assert.That(closed["tabs"]!.AsArray(), Is.Empty);
            AssertError(
                await client.CallToolAsync(
                    "browser_find",
                    new Dictionary<string, object?> { ["query"] = "x", ["tabId"] = tabId }
                ),
                ErrorCode.StaleHandle
            );
        }
        finally
        {
            window.Close();
        }
    }

    // An Agent tab thread's tab opens in the thread's own editor, of a project the window keeps in the background, and the
    // thread finds it there again, while the project the user shows gets no tab (#5489).
    [AvaloniaTest]
    public async Task A_threads_browser_tab_opens_in_its_own_project_kept_in_the_background()
    {
        await TestReset.ResetShellAsync();
        string directory = Path.Combine(
            BeutlHomeIsolation.CurrentHome!,
            "browser-thread-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        Project own = (await TestShell.Project.CreateProject(640, 360, new Rational(30), 44100, "Own", directory))!;
        Scene ownScene = own.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(ownScene);
        HeadlessTestHelpers.Settle();
        var ownEditor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        Project shown = (await TestShell.Project.CreateProject(640, 360, new Rational(30), 44100, "Shown", directory))!;
        TestShell.Editor.ActivateTabItem(shown.Items.OfType<Scene>().Single());
        HeadlessTestHelpers.Settle();
        var shownEditor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;

        await using var host = new AgentHostEndpoint(TestShell.Project, TestShell.Editor, new AiAgentConfig());
        await host.StartAsync();
        Guid thread = Guid.NewGuid();
        Assert.That(
            host.TurnHistory.TryBegin(thread, Guid.NewGuid(), ownEditor.HistoryManager, own.Uri!.LocalPath, ownEditor),
            Is.Not.Null
        );
        await using McpClient client = await ConnectAsync(host, thread);

        JsonObject opened = Success(await client.CallToolAsync("open_browser_tab"));
        string tabId = opened["tabId"]!.GetValue<string>();
        string[] listed =
        [
            .. Success(await client.CallToolAsync("list_browser_tabs"))["tabs"]!
                .AsArray()
                .Select(tab => tab!["tabId"]!.GetValue<string>()),
        ];
        WebBrowserTabViewModel[] ownTabs =
        [
            .. ownEditor
                .DockHost.Factory.EnumerateTools()
                .Select(tool => tool.ToolContext)
                .OfType<WebBrowserTabViewModel>(),
        ];

        Assert.Multiple(() =>
        {
            Assert.That(opened["sceneId"]!.GetValue<string>(), Is.EqualTo(ownScene.Id.Value.ToString()));
            Assert.That(ownTabs.Select(tab => tab.Agent.Id), Is.EqualTo(new[] { tabId }));
            Assert.That(
                shownEditor
                    .DockHost.Factory.EnumerateTools()
                    .Select(tool => tool.ToolContext)
                    .OfType<WebBrowserTabViewModel>(),
                Is.Empty
            );
            Assert.That(listed, Is.EqualTo(new[] { tabId }));
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(shown));
        });

        Success(await client.CallToolAsync("close_browser_tab", new Dictionary<string, object?> { ["tabId"] = tabId }));
        Assert.That(
            ownEditor
                .DockHost.Factory.EnumerateTools()
                .Select(tool => tool.ToolContext)
                .OfType<WebBrowserTabViewModel>(),
            Is.Empty
        );
    }

    [AvaloniaTest]
    public async Task An_agent_saves_files_without_the_question_and_the_rest_stay_the_users()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        var project = new Project { Uri = new Uri(Path.Combine(root.Path, "project.bep")) };
        var scene = new Scene { Uri = new Uri(Path.Combine(root.Path, "scene.scene")) };
        project.Items.Add(scene);
        var editor = new BrowserEditorContext(scene);
        using var vm = new WebBrowserTabViewModel(
            editor,
            s_page,
            new BrowserProfile(Path.Combine(root.Path, "profile.json"))
        );
        using var view = CreateView(vm, _ => "{}");
        var window = new Window
        {
            Content = view,
            Width = 480,
            Height = 420,
        };
        try
        {
            window.Show();
            vm.CompleteNavigation(s_page, true, false, false);
            BrowserAgentPermissions.Allow(vm.Profile, always: false);
            Popup options = view.FindControl<Popup>("DownloadOptionsPopup")!;

            // The file a page starts during the call is saved into the project, and not put on the timeline.
            await using (EditorBrowserPage page = await AcquireAsync())
            {
                Assert.That((await page.ReadDownloadAsync(default)).State, Is.EqualTo(BrowserDownloadState.None));
                await page.StartDownloadAsync(null, default);
                view.OnGeneratedDownloadRequested(null, "rain.mp3", new MemoryDownloadSource("rain.mp3"));
                // A second file of the same click waits, and does not hide how the first one ended.
                view.OnGeneratedDownloadRequested(null, "wind.mp3", new MemoryDownloadSource("wind.mp3"));
                BrowserDownload saved = await FinishAsync(page);
                Assert.Multiple(() =>
                {
                    Assert.That(saved.State, Is.EqualTo(BrowserDownloadState.Completed), saved.Error);
                    Assert.That(
                        saved.FilePath,
                        Is.EqualTo(Path.Combine(root.Path, "resources", "downloads", "rain.mp3"))
                    );
                    Assert.That(File.Exists(saved.FilePath), Is.True);
                    Assert.That(saved.ReceivedBytes, Is.EqualTo(3));
                    Assert.That(saved.IsReported, Is.False);
                    Assert.That(editor.Imported, Is.Empty);
                });
                Assert.That((await page.ReadDownloadAsync(default)).IsReported, Is.True);
            }

            await HeadlessTestHelpers.WaitUntilAsync(() => options.IsOpen);

            // The agent learns of the file the tab asks about, and can take it.
            await using (EditorBrowserPage page = await AcquireAsync())
            {
                Assert.That(await page.ReadOfferedDownloadAsync(default), Is.EqualTo("wind.mp3"));
                ReconcileException busy = (
                    await Assert.ThrowsAsync<ReconcileException>(async () =>
                        await page.StartDownloadAsync(
                            new BrowserDownloadRequest(new Uri("https://a.example/b.mp3")),
                            default
                        )
                    )
                )!;
                Assert.That(busy.Error.Code, Is.EqualTo(ErrorCode.BrowserDownloadFailed));
                await page.StartDownloadAsync(null, default);
                BrowserDownload taken = await FinishAsync(page);
                Assert.That(Path.GetFileName(taken.FilePath), Is.EqualTo("wind.mp3"), taken.Error);
                Assert.That(options.IsOpen, Is.False);

                // A call that starts nothing leaves nothing waiting.
                await page.StartDownloadAsync(null, default);
            }

            view.OnGeneratedDownloadRequested(null, "users.mp3", new MemoryDownloadSource("users.mp3"));
            await HeadlessTestHelpers.WaitUntilAsync(() => options.IsOpen);
            view.CloseBrowserPanel();
            await HeadlessTestHelpers.WaitUntilAsync(() => ((IBrowserTabAgentPage)view).OfferedDownload == null);

            // Stop ends a file that is being saved.
            await using (EditorBrowserPage page = await AcquireAsync())
            {
                await page.StartDownloadAsync(null, default);
                view.OnGeneratedDownloadRequested(
                    null,
                    "slow.mp3",
                    new MemoryDownloadSource("slow.mp3", endless: true)
                );
                await HeadlessTestHelpers.WaitUntilAsync(() => ((IBrowserTabAgentPage)view).Download!.IsRunning);
                Assert.That((await page.ReadDownloadAsync(default)).State, Is.EqualTo(BrowserDownloadState.Running));
                vm.Agent.Stop();
                await HeadlessTestHelpers.WaitUntilAsync(() => ((IBrowserTabAgentPage)view).Download!.Error != null);
            }

            // Nor does a wait go over to another tab that takes the view.
            using var next = new WebBrowserTabViewModel(editor, s_page, vm.Profile);
            await using (EditorBrowserPage page = await AcquireAsync(allow: true))
            {
                await page.StartDownloadAsync(null, default);
                view.DataContext = next;
                next.CompleteNavigation(s_page, true, false, false);
                Assert.That(((IBrowserTabAgentPage)view).Download, Is.Null);
            }

            view.OnGeneratedDownloadRequested(null, "next.mp3", new MemoryDownloadSource("next.mp3"));
            await HeadlessTestHelpers.WaitUntilAsync(() => options.IsOpen);

            Assert.That(
                Directory.GetFiles(Path.Combine(root.Path, "resources", "downloads")).Select(Path.GetFileName),
                Is.EquivalentTo(new[] { "rain.mp3", "wind.mp3" })
            );
        }
        finally
        {
            window.Close();
        }

        async Task<EditorBrowserPage> AcquireAsync(bool allow = false)
        {
            if (allow)
                BrowserAgentPermissions.Allow(vm.Profile, always: false);
            return new(
                vm,
                await vm.Agent.AcquireAsync(BrowserAgentAccess.Act, null, false, () => { }, () => null, default),
                () => new BrowserTabInfo(vm.Agent.Id, vm.CurrentUri.AbsoluteUri, null, false, true),
                () => null
            );
        }

        static async Task<BrowserDownload> FinishAsync(EditorBrowserPage page)
        {
            BrowserDownload? download = null;
            for (int i = 0; i < 200; i++)
            {
                download = await page.ReadDownloadAsync(default);
                if (download.State is BrowserDownloadState.Completed or BrowserDownloadState.Failed)
                    return download;
                await Task.Delay(20);
            }

            throw new TimeoutException("The download ended as " + download);
        }
    }

    private sealed class MemoryDownloadSource(string name, bool endless = false) : IBrowserDownloadSource
    {
        public bool IsGenerated => true;

        public async Task<string> SaveAsync(
            string directory,
            IProgress<(long Received, long? Total)>? progress,
            CancellationToken cancellationToken
        )
        {
            if (endless)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            await using var input = new MemoryStream([1, 2, 3]);
            return await BrowserMediaDownload.SaveAsync(
                input,
                directory,
                name,
                progress,
                cancellationToken,
                input.Length
            );
        }

        public void Dispose() { }
    }

    private static WebBrowserTabView CreateView(WebBrowserTabViewModel vm, Func<string, string?> page) =>
        new(uri => new NativeWebView { Source = uri }, () => (true, null, false))
        {
            PageScriptRunner = script => Task.FromResult(page(script)),
            DataContext = vm,
        };

    private static void Click(WebBrowserTabView view, string name) =>
        view.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
