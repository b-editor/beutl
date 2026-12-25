using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.Tutorials;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Beutl.Views.Tutorial;
using PixelSize = Beutl.Media.PixelSize;
using Point = Avalonia.Point;

namespace Beutl.HeadlessUITests;

// The start screen on a PC with an agent, which a script stands in for.
[TestFixture, NonParallelizable]
public sealed class AgentStartScreenTests
{
    private const string Request = "夏祭りの告知動画を15秒で作って。TikTokに載せます。";
    private static readonly Func<Task<string?>> s_noLoginPath = () => Task.FromResult<string?>(null);

    [AvaloniaTest]
    public async Task A_message_makes_a_project_and_the_agent_goes_on_in_its_tab()
    {
        await using var workspace = new AgentEditorTestWorkspace("agent-start", s_noLoginPath);
        await using var ui = await StartScreen.OpenAsync(workspace.Host);
        var sent = new TaskCompletionSource<AgentTurnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = (request, ct) =>
        {
            sent.TrySetResult(request);
            return finish.Task.WaitAsync(ct);
        };
        string clip = Path.Combine(ui.Location, "hanabi.mp4");
        File.WriteAllText(clip, "");
        await ui.Composer.AddFilesAsync([clip]);

        ui.Type(Request);
        ui.Capture("typed");
        ui.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        AgentTurnRequest request = await sent.Task.WaitAsync(TimeSpan.FromSeconds(30));

        const string Name = "夏祭りの告知動画を15秒で作って";
        Project project = TestShell.Project.CurrentProject.Value!;
        Scene scene = project.Items.OfType<Scene>().Single();
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        AgentTabViewModel tab = editor.FindToolTab<AgentTabViewModel>()!;
        await tab.InitializeAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Composer is { Prompt: null, Attachments.Count: 0 });
        Assert.Multiple(() =>
        {
            Assert.That(project.Uri!.LocalPath, Is.EqualTo(Path.Combine(ui.Location, Name, Name + ".bep")));
            Assert.That(TestShell.MainViewModel.ProjectList.IsExpanded.Value, Is.True, "The agent layout has the project list open.");
            Assert.That((tab.IsRunning, tab.ThreadTitle), Is.EqualTo((true, Request.TrimEnd('。'))));
            Assert.That(tab.Timeline.OfType<AgentUserItem>().Select(item => item.Text), Is.EqualTo(new[] { Request }));
            Assert.That((request.Text, request.Attachments!.Single().Path), Is.EqualTo((Request, clip)));
            Assert.That((request.Context!.SceneId, request.Context.FrameWidth, request.Context.FrameHeight),
                Is.EqualTo((scene.Id.Value.ToString("D"), 1920, 1080)));
            Assert.That(request.Context.ProjectNote, Does.Contain("frame size"), "The agent is told that the format is its to choose.");
        });

        finish.SetResult();
        await HeadlessTestHelpers.WaitUntilAsync(() => !tab.IsRunning);
    }

    // The shell that is asked for the agents can take seconds, in which the user already writes.
    [AvaloniaTest]
    [Platform(Exclude = "Win", Reason = "No shell is asked there.")]
    public async Task A_message_can_be_sent_while_the_agents_are_looked_for()
    {
        var shell = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var workspace = new AgentEditorTestWorkspace("agent-start-search", () => shell.Task);
        await using var ui = await StartScreen.OpenAsync(workspace.Host, isSearching: true);
        var sent = new TaskCompletionSource<AgentTurnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = (request, _) =>
        {
            sent.TrySetResult(request);
            return Task.CompletedTask;
        };

        ui.Type(Request);
        ui.Capture("searching");
        Assert.That((ui.Composer.Prompt, ui.Composer.CanSend), Is.EqualTo((Request, true)));

        ui.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        HeadlessTestHelpers.Render(2);
        ui.Capture("starting");
        Assert.That((ui.Composer.IsStarting, TestShell.Project.CurrentProject.Value), Is.EqualTo((true, (Project?)null)));

        shell.SetResult(null);
        AgentTurnRequest request = await sent.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await HeadlessTestHelpers.WaitUntilAsync(() => !ui.Composer.IsStarting);
        Assert.That((request.Text, ui.Composer.Prompt), Is.EqualTo((Request, (string?)null)));
    }

    [AvaloniaTest]
    public async Task A_template_gives_the_project_its_format()
    {
        await using var workspace = new AgentEditorTestWorkspace("agent-start-template", s_noLoginPath);
        await using var ui = await StartScreen.OpenAsync(workspace.Host);
        var sent = new TaskCompletionSource<AgentTurnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = (request, _) =>
        {
            sent.TrySetResult(request);
            return Task.CompletedTask;
        };

        ui.Start.Format.Value = ui.Start.Formats.Value.Single(format => format.Template?.Id == "builtin:portrait-short");
        ui.Type("Teaser");
        HeadlessTestHelpers.Click(ui.Find<Button>("SendButton"));
        AgentTurnRequest request = await sent.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Scene scene = TestShell.Project.CurrentProject.Value!.Items.OfType<Scene>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(scene.FrameSize.Value, Is.EqualTo(new PixelSize(1080, 1920)));
            Assert.That(request.Context!.ProjectNote, Is.Null, "The user chose the format.");
        });
    }

    [AvaloniaTest]
    public async Task A_retry_of_the_first_message_leaves_the_format_to_the_agent_too()
    {
        await using var workspace = new AgentEditorTestWorkspace("agent-start-retry", s_noLoginPath);
        await using var ui = await StartScreen.OpenAsync(workspace.Host);
        var requests = new List<AgentTurnRequest>();
        workspace.Bridge.Script = (request, _) =>
        {
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "できました。"));
            requests.Add(request);
            return Task.CompletedTask;
        };

        ui.Type(Request);
        ui.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await HeadlessTestHelpers.WaitUntilAsync(() => requests.Count == 1 && !ui.Composer.IsStarting);
        AgentTabViewModel tab = ((EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value).FindToolTab<AgentTabViewModel>()!;
        await tab.InitializeAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => !tab.IsRunning);

        Assert.That(tab.SelectedThread, Is.Not.Null, "The tab has the thread, though its turn can end while the tab loads it.");

        // The thread's controller goes while no tab shows the thread.
        AgentThreadMetadata thread = tab.SelectedThread!;
        await tab.NewThreadAsync();
        await tab.SelectThreadAsync(thread);
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.CanManage && tab.Timeline.OfType<AgentAssistantItem>().Any());
        await tab.RetryMessageAsync(tab.Timeline.OfType<AgentAssistantItem>().Single());
        await HeadlessTestHelpers.WaitUntilAsync(() => requests.Count == 2 && !tab.IsRunning);
        tab.Prompt = "もっと短くして";
        await tab.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => requests.Count == 3 && !tab.IsRunning);

        Assert.Multiple(() =>
        {
            Assert.That(requests.Select(request => request.Text), Is.EqualTo(new[] { Request, Request, "もっと短くして" }));
            Assert.That(requests.Select(request => request.Context!.ProjectNote is not null), Is.EqualTo(new[] { true, true, false }));
        });
    }

    [AvaloniaTest]
    public async Task A_project_that_cannot_be_made_leaves_the_message()
    {
        await using var workspace = new AgentEditorTestWorkspace("agent-start-failed", s_noLoginPath);
        await using var ui = await StartScreen.OpenAsync(workspace.Host);
        string file = Path.Combine(ui.Location, "notes.txt");
        File.WriteAllText(file, "");
        await ui.Composer.AddFilesAsync([file]);
        // No folder can be made in a file.
        TestShell.Configuration.EditorConfig.DefaultProjectDirectory.Value = file;
        using var notifications = new NotificationCapture(TestShell.Notifications);

        ui.Type("Teaser");
        await ui.Composer.SendAsync();
        HeadlessTestHelpers.Render(2);

        Assert.Multiple(() =>
        {
            Assert.That(notifications.Single().Type, Is.EqualTo(NotificationType.Error));
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
            Assert.That((ui.Composer.Prompt, ui.Composer.Attachments.Count), Is.EqualTo(("Teaser", 1)));
            Assert.That(ui.Composer.CanSend, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task A_provider_that_needs_a_sign_in_says_so_before_a_project_is_made()
    {
        using var clis = new TemporaryDirectory();
        Directory.CreateDirectory(clis.Path);
        string codex = AgentTabPhase5Tests.WriteCli(clis.Path, "codex", "codex-cli 0.165.0", authenticated: false);
        await using var host = new AgentTabTestWorkspace(probeVersions: true, readLoginPath: s_noLoginPath)
        {
            ProviderDescriptors = [AgentProviderDescriptor.Codex with { Command = codex }]
        };
        await using var ui = await StartScreen.OpenAsync(host);

        ui.Type("Teaser");
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Composer.Diagnostic?.Issue.Kind == AgentDiagnosticKind.AuthRequired);
        HeadlessTestHelpers.Render(5);
        await Task.Delay(400);
        ui.Capture("sign-in");
        Assert.That(ui.Composer.CanSend, Is.False);

        AgentTabPhase5Tests.WriteCli(clis.Path, "codex", "codex-cli 0.165.0", authenticated: true);
        HeadlessTestHelpers.Click(ui.Find<Button>("RecheckDiagnostic"));
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Composer.CanSend);
        Assert.That(ui.Composer.Prompt, Is.EqualTo("Teaser"));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Without_an_agent_the_screen_keeps_its_rail(bool hadAgent)
    {
        int shells = 0;
        await using var host = new AgentTabTestWorkspace(readLoginPath: () =>
        {
            shells++;
            return s_noLoginPath();
        })
        {
            ProviderDescriptors = [AgentProviderDescriptor.Codex with { Command = "/missing/codex" }],
            HasAgent = { Value = hadAgent }
        };
        await using var ui = await StartScreen.OpenAsync(host, hasAgent: false);

        Assert.Multiple(() =>
        {
            Assert.That(ui.View.FindControl<Control>("rail")!.IsVisible, Is.True);
            Assert.That(ui.View.FindControl<Control>("agentStart")!.IsVisible, Is.False);
            Assert.That(ui.Projects.Bounds.Width, Is.EqualTo(ui.Window.Width - 256));
            Assert.That(shells, Is.EqualTo(hadAgent && !OperatingSystem.IsWindows() ? 1 : 0), "Only an agent is worth a shell.");
        });
    }

    [AvaloniaTest]
    [Platform(Exclude = "Win", Reason = "No shell is asked there.")]
    public async Task An_agent_that_is_gone_does_not_take_the_composer_from_under_a_message()
    {
        var shell = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new AgentTabTestWorkspace(readLoginPath: () => shell.Task)
        {
            ProviderDescriptors = [AgentProviderDescriptor.Codex with { Command = "/missing/codex" }],
            HasAgent = { Value = true }
        };
        await using var ui = await StartScreen.OpenAsync(host, isSearching: true);

        ui.Type("Teaser");
        shell.SetResult(null);
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Composer.Diagnostic?.Issue.Kind == AgentDiagnosticKind.CliMissing);
        Assert.That((host.HasAgent.Value, ui.Composer.Prompt, ui.Composer.CanSend), Is.EqualTo((true, "Teaser", false)));
    }

    [AvaloniaTest]
    [TestCase(true, "blankProjectButton")]
    [TestCase(false, "createNewButton")]
    public async Task The_welcome_tutorial_points_at_the_button_that_is_there(bool hasAgent, string expected)
    {
        await using var host = new AgentTabTestWorkspace(readLoginPath: s_noLoginPath)
        {
            ProviderDescriptors = [AgentProviderDescriptor.Codex with { Command = hasAgent ? Environment.ProcessPath! : "/missing/codex" }]
        };
        await using var ui = await StartScreen.OpenAsync(host, hasAgent);

        TutorialStep step = WelcomeTutorial.Create().Steps.Single(step => step.Id == "welcome-create");
        Assert.That(step.TargetElements!.Select(target => TutorialOverlay.ResolveTargetElement(target, ui.Window)?.Name).OfType<string>(),
            Is.EqualTo(new[] { expected }));
    }

    [AvaloniaTest]
    public async Task The_projects_below_the_composer_are_one_line_until_the_user_asks_for_all()
    {
        await using var host = new AgentTabTestWorkspace(readLoginPath: s_noLoginPath);
        await using var ui = await StartScreen.OpenAsync(host, projects: 8);
        ui.Capture("idle");
        Assert.Multiple(() =>
        {
            Assert.That(ui.View.FindControl<Control>("rail")!.IsVisible, Is.False);
            Assert.That(ui.Shown, Is.EqualTo(ui.Files[..5]));
            Assert.That(ui.View.FindControl<TabStrip>("layoutTabs")!.IsVisible, Is.False);
        });

        // Another project takes the place of one that goes.
        TestShell.Configuration.ViewConfig.RecentProjects.Remove(ui.Files[1]);
        await HeadlessTestHelpers.WaitUntilAsync(() => !ui.Shown.Contains(ui.Files[1]));
        Assert.That(ui.Shown, Is.EqualTo(new[] { ui.Files[0], ui.Files[2], ui.Files[3], ui.Files[4], ui.Files[5] }));

        HeadlessTestHelpers.Click(ui.View.FindControl<Button>("showAllButton")!, ticks: 3);
        ui.Capture("all-projects");
        Assert.Multiple(() =>
        {
            Assert.That(ui.Shown, Has.Length.EqualTo(7));
            Assert.That(ui.View.FindControl<TabStrip>("layoutTabs")!.IsVisible, Is.True);
        });

        Button showAll = ui.View.FindControl<Button>("showAllButton")!;
        HeadlessTestHelpers.Click(showAll, ticks: 3);
        Assert.That(ui.Shown, Has.Length.EqualTo(5));

        // The whole list can still be closed once no more projects are left than fit in one line.
        HeadlessTestHelpers.Click(showAll, ticks: 3);
        foreach (string file in ui.Files[6..])
            TestShell.Configuration.ViewConfig.RecentProjects.Remove(file);
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Shown.Length == 5);
        Assert.That(showAll.IsVisible, Is.True);
        HeadlessTestHelpers.Click(showAll, ticks: 3);
        Assert.That((showAll.IsVisible, ui.View.FindControl<TabStrip>("layoutTabs")!.IsVisible), Is.EqualTo((false, false)));
    }

    // The composer is in the upper half of the screen, so what it lists opens below it.
    [AvaloniaTest]
    public async Task The_shortcuts_and_lists_of_the_composer_work_without_a_thread()
    {
        await using var host = new AgentTabTestWorkspace(readLoginPath: s_noLoginPath);
        host.Bridge.SuggestionCatalog = _ => [new("storyboard", "カット割りを考えます。", AgentComposerSuggestionKind.Skill)];
        await using var ui = await StartScreen.OpenAsync(host, projects: 6);
        var composer = ui.View.GetVisualDescendants().OfType<AgentComposerView>().Single();
        composer.FocusPrompt();

        AgentPermissionMode mode = ui.Composer.SelectedPermissionMode.Mode;
        ui.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Shift);
        await HeadlessTestHelpers.WaitUntilAsync(() => ui.Composer.CanConfigure && ui.Composer.SelectedPermissionMode.Mode != mode);

        var models = (Flyout)ui.Find<Button>("ModelButton").Flyout!;
        ui.Window.KeyPressQwerty(PhysicalKey.M, KeyGestureHelper.GetCommandModifier() == KeyModifiers.Meta
            ? RawInputModifiers.Meta : RawInputModifiers.Control);
        await HeadlessTestHelpers.WaitUntilAsync(() => models.IsOpen);
        HeadlessTestHelpers.Render(4);
        ui.Capture("model-picker");
        AssertOpensBelow((Control)models.Content!);
        models.Hide();

        composer.FocusPrompt();
        ui.Type("/");
        var suggestions = composer.FindControl<ListBox>("SuggestionsList")!;
        await HeadlessTestHelpers.WaitUntilAsync(() => composer.HasOpenSuggestions && suggestions.ItemCount == 1);
        // It slides into place as it fades in.
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return composer.FindControl<Border>("SuggestionsCard")!.Opacity == 1;
        });
        ui.Capture("suggestions");
        AssertOpensBelow(suggestions);

        void AssertOpensBelow(Control list)
        {
            Border card = ui.Find<Border>("ComposerCard");
            double top = list.TranslatePoint(default, ui.Window)!.Value.Y;
            Assert.Multiple(() =>
            {
                Assert.That(top, Is.GreaterThan(card.TranslatePoint(new Point(0, card.Bounds.Height), ui.Window)!.Value.Y));
                Assert.That(top + list.Bounds.Height, Is.LessThan(ui.Window.Bounds.Height));
            });
        }
    }

    [AvaloniaTest]
    [TestCase(480, 900)]
    [TestCase(640, 720)]
    [TestCase(1280, 720)]
    public async Task Everything_stays_inside_the_window(int width, int height)
    {
        await using var host = new AgentTabTestWorkspace(readLoginPath: s_noLoginPath);
        await using var ui = await StartScreen.OpenAsync(host, projects: 6, width: width, height: height);
        ui.Capture($"window-{width}");

        Control[] parts = [ui.Find<Border>("ComposerCard"), ui.Find<Button>("SendButton"), ui.Find<ComboBox>("formatPicker"),
            .. ui.View.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains("start-action")),
            ui.Projects];
        Assert.Multiple(() =>
        {
            foreach (Control part in parts)
            {
                Point left = part.TranslatePoint(default, ui.View)!.Value;
                Assert.That((left.X >= 0, left.X + part.Bounds.Width <= width), Is.EqualTo((true, true)), part.Name ?? part.ToString());
            }
            Assert.That(ui.Find<Border>("ComposerCard").Bounds.Width, Is.LessThanOrEqualTo(740));
        });
    }

    [AvaloniaTest]
    public async Task The_arrow_keys_pass_over_the_headings_of_the_formats()
    {
        await using var host = new AgentTabTestWorkspace(readLoginPath: s_noLoginPath);
        await using var ui = await StartScreen.OpenAsync(host);
        ui.Find<ComboBox>("formatPicker").Focus();

        ui.Window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        HeadlessTestHelpers.Settle();
        Assert.That(ui.Start.Format.Value?.Template?.Id, Is.EqualTo("builtin:landscape-hd"));

        ui.Window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
        HeadlessTestHelpers.Settle();
        Assert.That(ui.Start.Format.Value, Is.EqualTo(new ProjectFormatChoice()));
    }

    // The start screen of the test shell with an agent's host, a folder for the projects it makes and some recent ones.
    // Disposing puts the settings back.
    private sealed class StartScreen : IAsyncDisposable
    {
        private readonly IDisposable _dock = new AgentTabPhase5Tests.JapaneseDock();
        private readonly string[] _recent = [.. View_.RecentProjects];
        private readonly bool _expanded = View_.IsProjectListExpanded.Value;
        private readonly string? _directory = TestShell.Configuration.EditorConfig.DefaultProjectDirectory.Value;
        private readonly bool _tracksHistory = TestShell.Configuration.VersionControlConfig.EnableForNewProjects.Value;

        private static ViewConfig View_ => TestShell.Configuration.ViewConfig;

        public required AgentStartViewModel Start { get; init; }
        public required EditorHostFallback View { get; init; }
        public required Window Window { get; init; }
        public required string Location { get; init; }
        public required string[] Files { get; init; }
        public AgentTabViewModel Composer => Start.Composer;
        public ListBox Projects => View.FindControl<ListBox>("recentList")!;
        public string[] Shown => [.. Projects.Items.Cast<RecentProjectItem>().Select(item => item.FullName)];

        // Returns once the agents were looked for, or with isSearching while they are.
        public static async Task<StartScreen> OpenAsync(IAgentWorkspaceHost host, bool hasAgent = true, bool isSearching = false,
            int projects = 0, int width = 1280, int height = 720)
        {
            await TestReset.ResetShellAsync();
            string location = TestShell.NewWorkspace($"agent-start-{Guid.NewGuid():N}");
            string[] files = [.. Enumerable.Range(0, projects).Select(i =>
            {
                string file = Path.Combine(location, $"recent{i}", $"recent{i}.bep");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "{}");
                return file;
            })];
            var start = new AgentStartViewModel(host, location, TestShell.Project, TestShell.Editor,
                TestShell.MainViewModel.VersionControl, TestShell.Configuration,
                new ProjectTemplateLibrary(Path.Combine(location, "templates")));
            TestShell.MainViewModel.AgentStart = start;
            var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
            var ui = new StartScreen
            {
                Start = start,
                View = view,
                Window = new Window { Content = view, Width = width, Height = height, RequestedThemeVariant = ThemeVariant.Dark },
                Location = location,
                Files = files
            };
            View_.RecentProjects.Replace(files);
            TestShell.Configuration.EditorConfig.DefaultProjectDirectory.Value = location;
            TestShell.Configuration.VersionControlConfig.EnableForNewProjects.Value = false;
            ui.Window.Show();
            await HeadlessTestHelpers.WaitUntilAsync(() => host.HasAgent.Value == hasAgent
                && (!hasAgent || start.Composer.CanManage && (isSearching || start.Composer.CanChooseModel))
                && ui.Projects.Items.Cast<RecentProjectItem>().All(item => item.Status.Value is not null));
            HeadlessTestHelpers.Render(3);
            return ui;
        }

        public T Find<T>(string name) where T : Control
            => View.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

        public void Type(string text)
        {
            Find<AgentComposerPromptBox>("PromptBox").Focus();
            Window.KeyTextInput(text);
            HeadlessTestHelpers.Render(2);
        }

        public void Capture(string name) => HeadlessCapture.SaveIfRequested(Window, nameof(AgentStartScreenTests), name);

        public async ValueTask DisposeAsync()
        {
            Window.Close();
            TestShell.MainViewModel.AgentStart = null;
            Start.Dispose();
            await TestReset.ResetShellAsync();
            View_.IsProjectListExpanded.Value = _expanded;
            View_.RecentProjects.Replace(_recent);
            TestShell.Configuration.EditorConfig.DefaultProjectDirectory.Value = _directory;
            TestShell.Configuration.VersionControlConfig.EnableForNewProjects.Value = _tracksHistory;
            _dock.Dispose();
        }
    }
}
