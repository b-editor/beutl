using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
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
using Beutl.ViewModels.SettingsPages;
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
    public async Task The_tab_asks_before_an_agent_reads_or_acts_and_shows_that_it_is_at_work(int width, bool light)
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        string profilePath = Path.Combine(root.Path, "profile.json");
        var profile = new BrowserProfile(profilePath);
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), s_page, profile);
        using var view = CreateView(vm, _ => "{}");
        var window = new Window { Content = view, Width = width, Height = 420, RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark };
        try
        {
            window.Show();
            vm.CompleteNavigation(s_page, true, false, false);
            Grid panel = view.FindControl<Grid>("AgentPanel")!;
            TextBlock status = view.FindControl<TextBlock>("AgentStatusText")!;
            WrapPanel answers = view.FindControl<WrapPanel>("AgentAnswerButtons")!;
            Assert.That(panel.IsVisible, Is.False);

            int shown = 0;
            Task<BrowserTabAgentOperation> read = vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => shown++, default);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.Request.Value != null);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(panel.IsVisible, Is.True);
                Assert.That(status.Text, Is.EqualTo(string.Format(Strings.BrowserAgentAllowRead, "sounds.example")));
                Assert.That(answers.IsVisible, Is.True);
                Assert.That(view.FindControl<Button>("AgentStopButton")!.IsVisible, Is.False);
                Assert.That(view.FindControl<TextBlock>("AgentDetailText")!.IsVisible, Is.True);
                // The question is put in front of the user.
                Assert.That(shown, Is.EqualTo(1));
                Assert.That(read.IsCompleted, Is.False);
            });
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserAgentToolsTests), $"ask-read-{width}-{light}");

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

            // The site stays allowed for reading, in the profile, while acting on it is its own question.
            using (await vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => shown++, default))
                Assert.That(vm.Agent.Request.Value, Is.Null);
            Assert.That(new BrowserProfile(profilePath).AgentSites, Is.EqualTo(new[] { new BrowserAgentSite("sounds.example", false) }));
            Task<BrowserTabAgentOperation> act = vm.Agent.AcquireAsync(BrowserAgentAccess.Act, null, false, () => shown++, default);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.Request.Value != null);
            Assert.That(status.Text, Is.EqualTo(string.Format(Strings.BrowserAgentAllowAct, "sounds.example")));
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserAgentToolsTests), $"ask-act-{width}-{light}");
            Click(view, "AgentDenyButton");
            BrowserAgentException denied = (await Assert.ThrowsAsync<BrowserAgentException>(async () => await act))!;
            Assert.Multiple(() =>
            {
                Assert.That(denied.Refusal, Is.EqualTo(BrowserAgentRefusal.Denied));
                // Nothing was done in the tab, so it stops saying that an agent operates it.
                Assert.That(panel.IsVisible, Is.False);
                Assert.That(BrowserAgentPermissions.IsAllowed(profile, "sounds.example", BrowserAgentAccess.Act), Is.False);
                Assert.That(BrowserAgentPermissions.IsAllowed(profile, "sounds.example", BrowserAgentAccess.Read), Is.True);
            });

            // A site a navigation is about to open is the one asked for, not the page the tab still shows.
            Task<BrowserTabAgentOperation> navigate = vm.Agent.AcquireAsync(
                BrowserAgentAccess.Read, new Uri("https://other.example/"), true, () => shown++, default);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.Request.Value != null);
            Assert.That(vm.Agent.Request.Value, Is.EqualTo(new BrowserAgentRequest("other.example", BrowserAgentAccess.Read)));
            Click(view, "AgentAllowOnceButton");

            // Stop ends the call that holds the tab. Until the user answers again nothing is allowed, saved or not.
            BrowserTabAgentOperation held = await navigate;
            Assert.That(profile.AgentSites.Select(site => site.Host), Is.EqualTo(new[] { "sounds.example" }));
            Click(view, "AgentStopButton");
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(held.Stopped.IsCancellationRequested, Is.True);
                Assert.That(panel.IsVisible, Is.False);
                Assert.That(BrowserAgentPermissions.IsAllowed(profile, "sounds.example", BrowserAgentAccess.Read), Is.False);
                Assert.That(BrowserAgentPermissions.IsAllowed(profile, "other.example", BrowserAgentAccess.Read), Is.False);
            });
            held.Dispose();

            // The next call asks again. An answer brings the saved site back, and what was allowed once is gone.
            Task<BrowserTabAgentOperation> again = vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => shown++, default);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.Request.Value != null);
            Click(view, "AgentAllowOnceButton");
            (await again).Dispose();
            Assert.Multiple(() =>
            {
                Assert.That(BrowserAgentPermissions.IsAllowed(profile, "sounds.example", BrowserAgentAccess.Read), Is.True);
                Assert.That(BrowserAgentPermissions.IsAllowed(profile, "other.example", BrowserAgentAccess.Read), Is.False);
            });

            // Always, for acting, keeps the site in the profile for the next run of Beutl too.
            Task<BrowserTabAgentOperation> acting = vm.Agent.AcquireAsync(BrowserAgentAccess.Act, null, false, () => shown++, default);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.Request.Value != null);
            Click(view, "AgentAllowAlwaysButton");
            (await acting).Dispose();
            BrowserAgentPermissions.Reset();
            var reopened = new BrowserProfile(profilePath);
            Assert.Multiple(() =>
            {
                Assert.That(reopened.AgentSites, Is.EqualTo(new[] { new BrowserAgentSite("sounds.example", true) }));
                Assert.That(BrowserAgentPermissions.IsAllowed(reopened, "SOUNDS.example", BrowserAgentAccess.Act), Is.True);
                Assert.That(reopened.ClearAgentSites(), Is.True);
                Assert.That(new BrowserProfile(profilePath).AgentSites, Is.Empty);
                // A profile with no site allowed is written as it was before the browser tools.
                Assert.That(File.ReadAllText(profilePath), Does.Not.Contain("AgentSites"));
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void The_browser_settings_show_and_forget_the_sites_always_allowed()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        var profile = new BrowserProfile(Path.Combine(root.Path, "profile.json"));
        using var settings = new BrowserSettingsPageViewModel(profile, () => null);
        Assert.Multiple(() =>
        {
            Assert.That(settings.HasAgentSites.Value, Is.False);
            Assert.That(settings.AgentSitesDescription.Value, Is.EqualTo(Strings.BrowserAgentSitesNone));
        });

        BrowserAgentPermissions.Allow(profile, "sounds.example", BrowserAgentAccess.Read, always: true);
        BrowserAgentPermissions.Allow(profile, "Music.Example", BrowserAgentAccess.Act, always: true);
        BrowserAgentPermissions.Allow(profile, "once.example", BrowserAgentAccess.Read, always: false);
        Assert.Multiple(() =>
        {
            Assert.That(settings.HasAgentSites.Value, Is.True);
            Assert.That(settings.AgentSitesDescription.Value,
                Is.EqualTo(Strings.BrowserAgentSitesDescription + Environment.NewLine + "music.example, sounds.example"));
        });

        settings.ClearAgentSites();
        Assert.Multiple(() =>
        {
            Assert.That(settings.HasAgentSites.Value, Is.False);
            Assert.That(profile.AgentSites, Is.Empty);
            // What was allowed once goes with the saved sites.
            Assert.That(BrowserAgentPermissions.IsAllowed(profile, "once.example", BrowserAgentAccess.Read), Is.False);
        });
    }

    [AvaloniaTest]
    public async Task A_blank_tab_needs_no_permission_and_a_closed_tab_refuses()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), WebBrowserTabViewModel.BlankPage, new BrowserProfile(Path.Combine(root.Path, "profile.json")));
        using var view = CreateView(vm, _ => "{}");
        var window = new Window { Content = view, Width = 400, Height = 300 };
        try
        {
            window.Show();
            using (BrowserTabAgentOperation blank = await vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, default))
            {
                Assert.That(vm.Agent.Request.Value, Is.Null);
                Assert.That(blank.Host, Is.Empty);
            }

            // With no site to ask the user about, nothing is run in the tab: a script there could send it anywhere.
            BrowserAgentException refused = await Assert.ThrowsAsync<BrowserAgentException>(
                async () => await vm.Agent.AcquireAsync(BrowserAgentAccess.Act, null, false, () => { }, default));
            Assert.That(refused.Refusal, Is.EqualTo(BrowserAgentRefusal.Unavailable));

            // The tab moves on while the user answers. The call stays bound to the site they were asked about.
            vm.CompleteNavigation(s_page, true, false, false);
            Task<BrowserTabAgentOperation> asked = vm.Agent.AcquireAsync(BrowserAgentAccess.Act, null, false, () => { }, default);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.Request.Value != null);
            vm.CompleteNavigation(new Uri("https://elsewhere.example/"), true, false, false);
            vm.Agent.Answer(BrowserAgentAnswer.Once);
            using (BrowserTabAgentOperation bound = await asked)
                Assert.That(bound.Host, Is.EqualTo("sounds.example"));
            Assert.That(BrowserAgentPermissions.IsAllowed(vm.Profile, "elsewhere.example", BrowserAgentAccess.Read), Is.False);

            // Stop right after an answer, before the call goes on, wins: the answer allows nothing.
            Task<BrowserTabAgentOperation> answered = vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, default);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.Request.Value != null);
            vm.Agent.Answer(BrowserAgentAnswer.Always);
            vm.Agent.Stop();
            BrowserAgentException halted = (await Assert.ThrowsAsync<BrowserAgentException>(async () => await answered))!;
            Assert.That(halted.Refusal, Is.EqualTo(BrowserAgentRefusal.Stopped));
            Assert.That(vm.Profile.AgentSites, Is.Empty);

            // A call that waits for the user ends when the tab closes.
            Task<BrowserTabAgentOperation> waiting = vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, default);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.Request.Value != null);
            vm.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await waiting);
            await Assert.ThrowsAsync<ObjectDisposedException>(
                async () => await vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, default));
        }
        finally { window.Close(); }
    }

    // The page script compares the site with location.hostname, so both must write it the same way.
    [TestCase("https://Sounds.Example:8080/a", "sounds.example")]
    [TestCase("http://[::1]:8080/", "[::1]")]
    [TestCase("http://127.0.0.1/", "127.0.0.1")]
    [TestCase("https://bücher.example/", "xn--bcher-kva.example")]
    [TestCase("about:blank", "")]
    public void A_site_is_named_as_its_pages_name_it(string address, string host)
        => Assert.That(BrowserTabAgent.HostOf(new Uri(address)), Is.EqualTo(host));

    [AvaloniaTest]
    public async Task Stop_ends_a_wait_that_asks_the_page_nothing()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), s_page, new BrowserProfile(Path.Combine(root.Path, "profile.json")));
        using var view = CreateView(vm, _ => "{}");
        var window = new Window { Content = view, Width = 400, Height = 300 };
        try
        {
            window.Show();
            vm.CompleteNavigation(s_page, true, false, false);
            BrowserAgentPermissions.Allow(vm.Profile, "sounds.example", BrowserAgentAccess.Read, always: false);
            await using var page = new EditorBrowserPage(
                vm, await vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, default),
                () => new BrowserTabInfo(vm.Agent.Id, vm.CurrentUri.AbsoluteUri, null, false, true));

            Task waiting = page.DelayAsync(TimeSpan.FromMinutes(1), default).AsTask();
            HeadlessTestHelpers.Settle();
            Assert.That(waiting.IsCompleted, Is.False);
            Click(view, "AgentStopButton");

            ReconcileException stopped = (await Assert.ThrowsAsync<ReconcileException>(
                async () => await waiting.WaitAsync(TimeSpan.FromSeconds(10))))!;
            Assert.That(stopped.Error.Code, Is.EqualTo(ErrorCode.BrowserPermissionDenied));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task The_browser_tools_drive_a_tab_of_the_open_scene_over_mcp()
    {
        await TestReset.ResetShellAsync();
        string directory = Path.Combine(BeutlHomeIsolation.CurrentHome!, "browser-tools-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        Project project = (await TestShell.Project.CreateProject(640, 360, new Rational(30), 44100, "Browser", directory))!;
        Scene scene = project.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;

        await using var host = new AgentHostEndpoint(TestShell.Project, TestShell.Editor, UnavailableAgentAiBackend.Instance, new AiAgentConfig());
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        IList<McpClientTool> tools = await client.ListToolsAsync();
        string[] expected =
        [
            "list_browser_tabs", "open_browser_tab", "close_browser_tab", "browser_navigate", "browser_read_page",
            "browser_find", "browser_click", "browser_hover", "browser_type", "browser_press_key", "browser_scroll",
            "browser_evaluate", "browser_wait_for", "browser_handle_dialog"
        ];
        Assert.Multiple(() =>
        {
            Assert.That(tools.Select(tool => tool.Name), Is.SupersetOf(expected));
            foreach (McpClientTool tool in tools.Where(tool => expected.Contains(tool.Name)))
            {
                Assert.That(tool.JsonSchema.GetProperty("properties").TryGetProperty("instanceId", out _), Is.True, tool.Name);
                Assert.That(tool.ProtocolTool.Annotations?.ReadOnlyHint ?? false,
                    Is.EqualTo(tool.Name is "list_browser_tabs" or "browser_read_page" or "browser_find" or "browser_wait_for"), tool.Name);
            }
        });

        // With no tab, a page tool says how to get one.
        AssertError(await client.CallToolAsync("browser_read_page"), ErrorCode.BrowserUnavailable);

        JsonObject opened = Success(await client.CallToolAsync("open_browser_tab"));
        string tabId = opened["tabId"]!.GetValue<string>();
        WebBrowserTabViewModel vm = editor.DockHost.Factory.EnumerateTools().Select(tool => tool.ToolContext)
            .OfType<WebBrowserTabViewModel>().Single();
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
            return JsonSerializer.Serialize(new JsonObject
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
                    ["pageHeight"] = 600
                },
                ["content"] = "link \"Rain\" [e1]",
                ["cursor"] = 0,
                ["nextCursor"] = null,
                ["totalLines"] = 1,
                ["truncated"] = false,
                ["element"] = "link \"Rain\" [e1]",
                ["obscuredBy"] = null
            }.ToJsonString());
        });
        var window = new Window { Content = view, Width = 480, Height = 360 };
        try
        {
            window.Show();
            var address = new Uri(s_page, "?q=private");
            vm.CompleteNavigation(address, true, false, false);
            vm.SetPageTitle(address, "Private search");

            // Of a site the user has not let the agent read, the listing names only the site.
            JsonNode hidden = Success(await client.CallToolAsync("list_browser_tabs"))["tabs"]!.AsArray().Single()!;
            Assert.Multiple(() =>
            {
                Assert.That(hidden["url"]!.GetValue<string>(), Is.EqualTo("https://sounds.example"));
                Assert.That(hidden["title"], Is.Null);
            });

            // The call waits for the user, who allows the site in the tab.
            Task<ModelContextProtocol.Protocol.CallToolResult> reading = client.CallToolAsync("browser_read_page").AsTask();
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.Request.Value != null);
            Assert.That(scripts, Is.Empty);
            Click(view, "AgentAllowOnceButton");
            JsonObject read = Success(await reading);
            Assert.Multiple(() =>
            {
                Assert.That(read["content"]!.GetValue<string>(), Is.EqualTo("link \"Rain\" [e1]"));
                Assert.That(read["page"]!["tabId"]!.GetValue<string>(), Is.EqualTo(tabId));
                Assert.That(read["page"]!["title"]!.GetValue<string>(), Is.EqualTo("Library"));
                Assert.That(read["notice"]!.GetValue<string>(), Does.Contain("untrusted"));
                // The page script runs for the allowed site only.
                Assert.That(scripts.Single(), Does.EndWith(",null,\"sounds.example\")"));
            });

            // The user has gone to another scene. The question brings the tab's own scene back, or they would not see it.
            Scene second = ProjectOperations.AddScene(project, new SceneCreateOptions(
                640, 360, TimeSpan.Zero, TimeSpan.FromSeconds(5), "Second"));
            ProjectOperations.Save(project);
            TestShell.Editor.ActivateTabItem(second);
            HeadlessTestHelpers.Settle();
            Assert.That(TestShell.Editor.SelectedTabItem.Value!.Context.Value, Is.Not.SameAs(editor));

            // Acting is refused when the user says no, and nothing reaches the page.
            Task<ModelContextProtocol.Protocol.CallToolResult> clicking = client.CallToolAsync(
                "browser_click", new Dictionary<string, object?> { ["ref"] = "e1", ["tabId"] = tabId }).AsTask();
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.Request.Value is { Access: BrowserAgentAccess.Act });
            Assert.That(TestShell.Editor.SelectedTabItem.Value!.Context.Value, Is.SameAs(editor));
            Click(view, "AgentDenyButton");
            AssertError(await clicking, ErrorCode.BrowserPermissionDenied);
            Assert.That(scripts, Has.Count.EqualTo(1));

            JsonObject listed = Success(await client.CallToolAsync("list_browser_tabs"));
            Assert.That(listed["tabs"]!.AsArray().Select(tab => tab!["url"]!.GetValue<string>()), Is.EqualTo(new[] { address.AbsoluteUri }));

            // A tab the user does not let the agent open is closed again, and the one used last stays the default.
            Task<ModelContextProtocol.Protocol.CallToolResult> opening = client.CallToolAsync(
                "open_browser_tab", new Dictionary<string, object?> { ["url"] = "https://refused.example/" }).AsTask();
            WebBrowserTabViewModel[] Tabs() => editor.DockHost.Factory.EnumerateTools().Select(tool => tool.ToolContext)
                .OfType<WebBrowserTabViewModel>().ToArray();
            await HeadlessTestHelpers.WaitUntilAsync(() => Tabs().Length == 2);
            WebBrowserTabViewModel refused = Tabs().Single(tab => !ReferenceEquals(tab, vm));
            using var refusedView = CreateView(refused, _ => null);
            await HeadlessTestHelpers.WaitUntilAsync(() => refused.Agent.Request.Value != null);
            refused.Agent.Answer(BrowserAgentAnswer.Deny);
            AssertError(await opening, ErrorCode.BrowserPermissionDenied);
            Assert.That(Tabs(), Is.EqualTo(new[] { vm }));
            Assert.That(Success(await client.CallToolAsync("browser_read_page"))["page"]!["tabId"]!.GetValue<string>(), Is.EqualTo(tabId));

            JsonObject closed = Success(await client.CallToolAsync("close_browser_tab", new Dictionary<string, object?> { ["tabId"] = tabId }));
            Assert.That(closed["tabs"]!.AsArray(), Is.Empty);
            AssertError(await client.CallToolAsync("browser_find", new Dictionary<string, object?> { ["query"] = "x", ["tabId"] = tabId }),
                ErrorCode.StaleHandle);
        }
        finally { window.Close(); }
    }

    private static WebBrowserTabView CreateView(WebBrowserTabViewModel vm, Func<string, string?> page)
        => new(uri => new NativeWebView { Source = uri }, () => (true, null, false))
        {
            PageScriptRunner = script => Task.FromResult(page(script)),
            DataContext = vm
        };

    private static void Click(WebBrowserTabView view, string name)
        => view.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
