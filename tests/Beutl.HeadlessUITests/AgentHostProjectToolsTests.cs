using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.AgentToolkit.Common;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using ModelContextProtocol.Client;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

// The files of the projects that a running editor has loaded, as agents rename and copy them.
[TestFixture, NonParallelizable]
public sealed class AgentHostProjectToolsTests
{
    private AgentHostEndpoint _host = null!;
    private McpClient _client = null!;

    [TearDown]
    public async Task TearDown()
    {
        await _client.DisposeAsync();
        await _host.DisposeAsync();
        await TestReset.ResetShellAsync();
    }

    [AvaloniaTest]
    public async Task The_shown_project_and_its_scene_are_renamed_and_stay_open()
    {
        (Project project, Scene scene, _) = await StartAsync("AgentRename");
        string before = project.Uri!.LocalPath, sceneBefore = scene.Uri!.LocalPath;
        scene.Duration.Value = MediaTime.FromSeconds(73);

        JsonObject renamed = Success(await CallAsync("rename_project", scene, ("name", "Renamed")));
        JsonObject renamedScene = Success(await CallAsync("rename_scene", scene, ("name", "Opening")));
        HeadlessTestHelpers.Settle();

        Project now = TestShell.Project.CurrentProject.Value!;
        Scene sceneNow = now.Items.OfType<Scene>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(renamed["projectFile"]!.GetValue<string>(), Is.EqualTo(now.Uri!.LocalPath).And.EndsWith("Renamed.bep"));
            Assert.That(renamedScene["sceneFile"]!.GetValue<string>(), Is.EqualTo(sceneNow.Uri!.LocalPath).And.EndsWith("Opening.scene"));
            Assert.That(sceneNow.Id.Value, Is.EqualTo(scene.Id.Value));
            Assert.That(sceneNow.Name.Value, Is.EqualTo("Opening"));
            Assert.That(sceneNow.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(73)), "the edits were saved");
            Assert.That(File.Exists(before) || File.Exists(sceneBefore), Is.False);
        });

        // The scene is worked on under the same ID, and a name that it has already changes nothing.
        Success(await CallAsync("read_document_summary", scene));
        Assert.That(Success(await CallAsync("rename_scene", scene, ("name", "Opening")))["sceneFile"]!.GetValue<string>(), Is.EqualTo(sceneNow.Uri!.LocalPath));
        Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(now));
    }

    [AvaloniaTest]
    public async Task A_project_in_the_background_is_renamed_there_and_copied_with_its_edits()
    {
        (Project aside, _, EditViewModel opened) = await TestShell.OpenNewSceneAsync("AgentBackground");
        Assert.That(await opened.SaveAsync(), Is.True);
        string before = aside.Uri!.LocalPath;
        await TestShell.Project.CloseProjectAsync();
        (Project shown, _, _) = await StartAsync("AgentInFront");
        string folder = TestShell.NewWorkspace($"agent-packages-{Guid.NewGuid():N}");
        Success(await _client.CallToolAsync("open_project", new Dictionary<string, object?> { ["path"] = before }));
        Scene scene = TestShell.Sessions.Find(before)!.Project.Items.OfType<Scene>().Single();

        JsonObject renamed = Success(await CallAsync("rename_project", scene, ("name", "Behind")));
        string file = renamed["projectFile"]!.GetValue<string>();
        ProjectSession session = TestShell.Sessions.Find(file)!;
        Scene there = session.Project.Items.OfType<Scene>().Single();
        there.Duration.Value = MediaTime.FromSeconds(41);
        JsonObject package = Success(await CallAsync("export_project_package", scene, ("outputPath", Path.Combine(folder, "copy"))));
        JsonObject placed = Success(await _client.CallToolAsync("import_project_package", new Dictionary<string, object?>
        {
            ["path"] = package["outputPath"]!.GetValue<string>(),
            ["destinationDirectory"] = Path.Combine(folder, "placed"),
        }));

        var copy = CoreSerializer.RestoreFromUri<Project>(new Uri(placed["projectFile"]!.GetValue<string>()));
        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(shown), "what the user looks at stays");
            Assert.That(there.Id.Value, Is.EqualTo(scene.Id.Value));
            Assert.That(copy.Items.OfType<Scene>().Single().Duration.Value, Is.EqualTo(MediaTime.FromSeconds(41)));
            Assert.That(TestShell.Sessions.Find(placed["projectFile"]!.GetValue<string>()), Is.Not.Null, "it is loaded in the background");
        });
    }

    [AvaloniaTest]
    public async Task A_rename_that_cannot_be_done_says_why_and_leaves_the_project_open()
    {
        (Project project, Scene scene, EditViewModel editor) = await StartAsync("AgentRefused");
        string file = project.Uri!.LocalPath;
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(file))!, "Taken"));
        using var notifications = new NotificationCapture(TestShell.Notifications);

        JsonObject taken = Payload(await CallAsync("rename_project", scene, ("name", "Taken")))["error"]!.AsObject();
        AssertError(await CallAsync("rename_project", scene, ("name", "a/b")), ErrorCode.ValidationRejected);
        Scene now = TestShell.Project.CurrentProject.Value!.Items.OfType<Scene>().Single();
        using (TestShell.Editor.WorkspaceFor(TestShell.Project.CurrentProject.Value!).BeginObservedOutputOperation())
            AssertError(await CallAsync("rename_scene", now, ("name", "Other")), ErrorCode.WorkspaceBusy);

        Assert.Multiple(() =>
        {
            Assert.That(taken["code"]!.GetValue<string>(), Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(taken["message"]!.GetValue<string>(), Is.EqualTo(Beutl.Language.MessageStrings.AlreadyExists));
            Assert.That(TestShell.Project.CurrentProject.Value!.Uri!.LocalPath, Is.EqualTo(file));
            Assert.That(notifications.All, Is.Empty, "the agent hears of it, and not the user");
        });
    }

    // The agent of the Agent tab works in the folder of the project that it renames.
    [AvaloniaTest]
    public async Task A_turn_that_renames_its_own_project_goes_on_in_its_thread()
    {
        (_, Scene scene, EditViewModel editor) = await StartAsync("AgentOwn");
        string home = TestShell.NewWorkspace($"agent-rename-home-{Guid.NewGuid():N}");
        string? renamed = null;
        var bridge = new AgentTabTestBridge
        {
            Script = async (turn, _) =>
            {
                await using McpClient own = await ConnectAsync(_host, turn.ThreadId);
                var target = new Dictionary<string, object?> { ["sceneId"] = scene.Id.Value.ToString() };
                string file = Success(await own.CallToolAsync("rename_project", new Dictionary<string, object?>(target) { ["name"] = "Mine" }))["projectFile"]!.GetValue<string>();
                Success(await own.CallToolAsync("read_document_summary", target));
                renamed = file;
            }
        };
        var config = new AiAgentConfig
        {
            StdioCommand = { Value = "test-mcp" },
            CodexExecutablePath = { Value = Environment.ProcessPath! },
            DefaultRuntimeProviderId = { Value = "codex" }
        };
        await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(home), new AgentBinaryLocator(probeVersions: false));
        var workspace = new BeutlAgentWorkspaceHost(runtime, _host, config, home);
        IAgentWorkspaceHost? before = TestShell.Editor.AgentWorkspaceHost;
        TestShell.Editor.AgentWorkspaceHost = workspace;
        try
        {
            using AgentTabViewModel tab = workspace.CreateWorkspace(editor)!;
            await tab.InitializeAsync();
            tab.Prompt = "Call this project Mine";
            await tab.SendAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() => renamed is not null && runtime.GetActiveThreads().Count == 0, TestLimits.Hang, "The turn did not end.");

            AgentThreadMetadata thread = (await runtime.ListThreadsAsync(renamed!)).Single();
            Assert.That(TestShell.Project.CurrentProject.Value!.Uri!.LocalPath, Is.EqualTo(renamed));
            Assert.That((await runtime.LoadTimelineAsync(renamed!, thread.Id)).OfType<AgentTurnCompleted>(), Has.One.Items);
        }
        finally
        {
            TestShell.Editor.AgentWorkspaceHost = before;
            await workspace.ThreadSessions.DisposeAsync();
        }
    }

    private async Task<(Project, Scene, EditViewModel)> StartAsync(string name)
    {
        (Project, Scene, EditViewModel) opened = await TestShell.OpenNewSceneAsync(name);
        _host = new AgentHostEndpoint(TestShell.Project, TestShell.Editor, new AiAgentConfig());
        await _host.StartAsync();
        _client = await ConnectAsync(_host);
        return opened;
    }

    private async Task<ModelContextProtocol.Protocol.CallToolResult> CallAsync(string tool, Scene scene, params (string Name, object? Value)[] arguments)
        => await _client.CallToolAsync(tool, new Dictionary<string, object?>(
            arguments.Select(argument => KeyValuePair.Create(argument.Name, argument.Value)))
        { ["sceneId"] = scene.Id.Value.ToString() });
}
