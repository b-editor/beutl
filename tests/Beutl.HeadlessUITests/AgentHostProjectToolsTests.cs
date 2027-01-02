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

        // A name that is taken leaves it loaded, for the project and for the scene.
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(before))!, "Occupied"));
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(scene.Uri!.LocalPath))!, "Occupied"));
        AssertError(await CallAsync("rename_project", scene, ("name", "Occupied")), ErrorCode.ValidationRejected);
        AssertError(await CallAsync("rename_scene", scene, ("name", "Occupied")), ErrorCode.ValidationRejected);
        Assert.That(TestShell.Sessions.Find(before), Is.Not.Null);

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

    [AvaloniaTest]
    public async Task Files_in_the_folder_of_a_scene_follow_its_rename()
    {
        (Project project, _, EditViewModel opened) = await TestShell.OpenNewSceneAsync("AgentOwn");
        Assert.That(await opened.SaveAsync(), Is.True);
        string file = project.Uri!.LocalPath, folder = Path.GetDirectoryName(file)!;
        await TestShell.Project.CloseProjectAsync();
        string copy = Path.Combine(TestShell.NewWorkspace($"agent-copy-{Guid.NewGuid():N}"), Path.GetFileName(folder));
        foreach (string source in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(copy, Path.GetRelativePath(folder, source));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target);
        }

        await TestShell.Project.OpenProject(Path.Combine(copy, Path.GetFileName(file)));
        await StartHostAsync();
        Success(await _client.CallToolAsync("open_project", new Dictionary<string, object?> { ["path"] = file }));
        Project own = TestShell.Sessions.Find(file)!.Project;
        Guid scene = own.Items.OfType<Scene>().Single().Id.Value;
        EditViewModel editor = AgentRequestEditor.EditorsOf(TestShell.Editor, own).Single();

        string home = TestShell.NewWorkspace($"agent-rename-home-{Guid.NewGuid():N}");
        string? renamed = null;
        Guid threadId = default;
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renameScene = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? sceneRenamed = null;
        var bridge = new AgentTabTestBridge
        {
            Script = async (turn, token) =>
            {
                threadId = turn.ThreadId;
                await using McpClient client = await ConnectAsync(_host, turn.ThreadId);
                string now = Success(await client.CallToolAsync("rename_project", Target(("name", "Mine"))))["projectFile"]!.GetValue<string>();
                Success(await client.CallToolAsync("add_marker", Target(("timeSeconds", 1), ("name", "Here"))));
                renamed = now;
                await renameScene.Task.WaitAsync(token);
                sceneRenamed = Success(await client.CallToolAsync("rename_scene", Target(("name", "Opening"))))["sceneFile"]!.GetValue<string>();
                await looked.Task.WaitAsync(token);

                Dictionary<string, object?> Target(params (string Name, object? Value)[] arguments)
                    => new(arguments.Select(argument => KeyValuePair.Create(argument.Name, argument.Value))) { ["sceneId"] = scene.ToString() };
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
        (IAgentWorkspaceHost? workspaceBefore, AgentHostEndpoint? hostBefore) = (TestShell.Editor.AgentWorkspaceHost, TestShell.Editor.AgentHost);
        workspace.ThreadSessions.BeginProjectActivity = workspaceBefore!.ThreadSessions.BeginProjectActivity;
        (TestShell.Editor.AgentWorkspaceHost, TestShell.Editor.AgentHost) = (workspace, _host);
        try
        {
            using AgentTabViewModel tab = workspace.CreateWorkspace(editor)!;
            await tab.InitializeAsync();
            // A message that waits in another thread of the project.
            AgentThreadController waiting = workspace.ThreadSessions.ForProject(file).GetOrCreate(workspace, Guid.NewGuid());
            string sceneFolder = Path.GetDirectoryName(own.Items.OfType<Scene>().Single().Uri!.LocalPath)!;
            Assert.That(sceneFolder, Is.Not.EqualTo(folder));
            string note = Path.Combine(sceneFolder, "notes.txt");
            File.WriteAllText(note, "notes");
            var queued = new AgentQueuedMessage(editor, AgentProviderDescriptor.Codex, "Later", includeSceneContext: false, [new(note, "notes.txt", "text/plain", null, false)], [], null)
            {
                SendAt = DateTimeOffset.UtcNow.AddDays(1)
            };
            await waiting.SubmitAsync(queued);
            tab.Prompt = "Call this project Mine";
            _ = tab.SendAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() => renamed is not null, TestLimits.Hang, "The turn did not go on.");
            HeadlessTestHelpers.Settle();

            // The window has seen the project leave its old name, and the turn goes on under the new one.
            AgentThreadController? controller = workspace.ThreadSessions.ForProject(renamed!).Find(threadId);
            Assert.That(controller, Is.Not.Null);
            Assert.That(controller!.IsRunning && !controller.IsStopping, Is.True);
            Assert.That(queued.Scene, Is.EqualTo(TestShell.Sessions.Find(renamed!)!.Project.Items.OfType<Scene>().Single().Uri),
                "the waiting message follows its scene to the new folder");
            string moved = Path.Combine(Path.GetDirectoryName(renamed!)!, Path.GetRelativePath(folder, note));
            Assert.That(queued.Attachments.Single().Path, Is.EqualTo(moved));
            renameScene.SetResult();
            await HeadlessTestHelpers.WaitUntilAsync(() => sceneRenamed is not null, TestLimits.Hang, "The scene was not renamed.");
            Assert.That(queued.Scene, Is.EqualTo(TestShell.Sessions.Find(renamed!)!.Project.Items.OfType<Scene>().Single().Uri),
                "and to its own new name");
            AgentProjectThreadSessions sessions = workspace.ThreadSessions.ForProject(renamed!);
            string expected = Path.Combine(Path.GetDirectoryName(sceneRenamed!)!, "notes.txt");
            Assert.That(File.Exists(expected), Is.True);
            waiting.RemoveQueuedMessage(queued);
            workspace.LaunchMarkdownFileManagerAsync = _ => Task.FromResult(true);
            string relative = Path.GetRelativePath(Path.GetDirectoryName(renamed!)!, moved);
            EditViewModel reopened = AgentRequestEditor.EditorsOf(TestShell.Editor, TestShell.Sessions.Find(renamed!)!.Project).Single();
            bool revealed = await workspace.TryOpenMarkdownLinkAsync(reopened, renamed!,
                new AgentMarkdownLink(AgentMarkdownLinkKind.LocalFile, LocalPath: relative), CancellationToken.None);
            looked.SetResult();
            Assert.Multiple(() =>
            {
                Assert.That(revealed, Is.True, "a relative link follows the file");
                Assert.That(queued.Attachments.Single().Path, Is.EqualTo(expected));
                Assert.That(sessions.MovedFiles.Find(moved), Is.EqualTo(expected));
            });
        }
        finally
        {
            (TestShell.Editor.AgentWorkspaceHost, TestShell.Editor.AgentHost) = (workspaceBefore, hostBefore);
            await workspace.ThreadSessions.DisposeAsync();
        }
    }

    // The agent of the Agent tab works in the folder of the project that it renames, which is in the background here. The window
    // shows a copy of it, whose scene has the same ID.
    [AvaloniaTest]
    public async Task A_turn_that_renames_its_own_project_goes_on_there_and_in_its_thread()
    {
        (Project project, _, EditViewModel opened) = await TestShell.OpenNewSceneAsync("AgentOwn");
        Assert.That(await opened.SaveAsync(), Is.True);
        string file = project.Uri!.LocalPath, folder = Path.GetDirectoryName(file)!;
        await TestShell.Project.CloseProjectAsync();
        string copy = Path.Combine(TestShell.NewWorkspace($"agent-copy-{Guid.NewGuid():N}"), Path.GetFileName(folder));
        foreach (string source in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(copy, Path.GetRelativePath(folder, source));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target);
        }

        await TestShell.Project.OpenProject(Path.Combine(copy, Path.GetFileName(file)));
        await StartHostAsync();
        Success(await _client.CallToolAsync("open_project", new Dictionary<string, object?> { ["path"] = file }));
        Project own = TestShell.Sessions.Find(file)!.Project;
        Guid scene = own.Items.OfType<Scene>().Single().Id.Value;
        EditViewModel editor = AgentRequestEditor.EditorsOf(TestShell.Editor, own).Single();

        string home = TestShell.NewWorkspace($"agent-rename-home-{Guid.NewGuid():N}");
        string? renamed = null;
        Guid threadId = default;
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renameScene = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? sceneRenamed = null;
        var bridge = new AgentTabTestBridge
        {
            Script = async (turn, token) =>
            {
                if (renamed is not null)
                {
                    again.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }

                threadId = turn.ThreadId;
                await using McpClient client = await ConnectAsync(_host, turn.ThreadId);
                string now = Success(await client.CallToolAsync("rename_project", Target(("name", "Mine"))))["projectFile"]!.GetValue<string>();
                Success(await client.CallToolAsync("add_marker", Target(("timeSeconds", 1), ("name", "Here"))));
                renamed = now;
                await renameScene.Task.WaitAsync(token);
                sceneRenamed = Success(await client.CallToolAsync("rename_scene", Target(("name", "Opening"))))["sceneFile"]!.GetValue<string>();
                await looked.Task.WaitAsync(token);

                Dictionary<string, object?> Target(params (string Name, object? Value)[] arguments)
                    => new(arguments.Select(argument => KeyValuePair.Create(argument.Name, argument.Value))) { ["sceneId"] = scene.ToString() };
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
        (IAgentWorkspaceHost? workspaceBefore, AgentHostEndpoint? hostBefore) = (TestShell.Editor.AgentWorkspaceHost, TestShell.Editor.AgentHost);
        workspace.ThreadSessions.BeginProjectActivity = workspaceBefore!.ThreadSessions.BeginProjectActivity;
        (TestShell.Editor.AgentWorkspaceHost, TestShell.Editor.AgentHost) = (workspace, _host);
        try
        {
            using AgentTabViewModel tab = workspace.CreateWorkspace(editor)!;
            await tab.InitializeAsync();
            // A message that waits in another thread of the project.
            AgentThreadController waiting = workspace.ThreadSessions.ForProject(file).GetOrCreate(workspace, Guid.NewGuid());
            var queued = new AgentQueuedMessage(editor, AgentProviderDescriptor.Codex, "Later", includeSceneContext: false, [], [], null)
            {
                SendAt = DateTimeOffset.UtcNow.AddDays(1)
            };
            await waiting.SubmitAsync(queued);
            tab.Prompt = "Call this project Mine";
            _ = tab.SendAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() => renamed is not null, TestLimits.Hang, "The turn did not go on.");
            HeadlessTestHelpers.Settle();

            // The window has seen the project leave its old name, and the turn goes on under the new one.
            AgentThreadController? controller = workspace.ThreadSessions.ForProject(renamed!).Find(threadId);
            Assert.That(controller, Is.Not.Null);
            Assert.That(controller!.IsRunning && !controller.IsStopping, Is.True);
            Assert.That(queued.Scene, Is.EqualTo(TestShell.Sessions.Find(renamed!)!.Project.Items.OfType<Scene>().Single().Uri),
                "the waiting message follows its scene to the new folder");
            renameScene.SetResult();
            await HeadlessTestHelpers.WaitUntilAsync(() => sceneRenamed is not null, TestLimits.Hang, "The scene was not renamed.");
            Assert.That(queued.Scene, Is.EqualTo(TestShell.Sessions.Find(renamed!)!.Project.Items.OfType<Scene>().Single().Uri),
                "and to its own new name");
            AgentProjectThreadSessions sessions = workspace.ThreadSessions.ForProject(renamed!);
            Assert.That(sessions.IsReopening, Is.False);
            Assert.That((sessions.EditorToSend(queued)?.Object as Scene)?.Uri, Is.EqualTo(queued.Scene), "and finds its editor there");
            waiting.RemoveQueuedMessage(queued);
            looked.SetResult();
            await HeadlessTestHelpers.WaitUntilAsync(() => renamed is not null && runtime.GetActiveThreads().Count == 0, TestLimits.Hang, "The turn did not end.");

            AgentThreadMetadata thread = (await runtime.ListThreadsAsync(renamed!)).Single();
            Assert.That((await runtime.LoadTimelineAsync(renamed!, thread.Id)).OfType<AgentTurnCompleted>(), Has.One.Items);
            Assert.That(TestShell.Sessions.Find(renamed!)!.Project.Items.OfType<Scene>().Single().Markers, Has.One.Items);
            Assert.That(TestShell.Project.CurrentProject.Value!.Items.OfType<Scene>().Single().Markers, Is.Empty, "the copy is another project");

            // A rename by the user still stops the turns.
            EditViewModel reopened = AgentRequestEditor.EditorsOf(TestShell.Editor, TestShell.Sessions.Find(renamed!)!.Project).Single();
            using AgentTabViewModel next = workspace.CreateWorkspace(reopened)!;
            await next.InitializeAsync();
            next.Prompt = "Wait";
            _ = next.SendAsync();
            await again.Task.WaitAsync(TestLimits.Hang);
            string? byUser = await new ProjectDiskRename(TestShell.Project, TestShell.Editor) { PromptNewNameAsync = _ => Task.FromResult<string?>("Yours") }
                .RenameAsync(renamed!);
            Assert.That(byUser, Is.Not.Null);
            await HeadlessTestHelpers.WaitUntilAsync(() => runtime.GetActiveThreads().Count == 0, TestLimits.Hang, "The turn did not stop.");
        }
        finally
        {
            (TestShell.Editor.AgentWorkspaceHost, TestShell.Editor.AgentHost) = (workspaceBefore, hostBefore);
            await workspace.ThreadSessions.DisposeAsync();
        }
    }

    private async Task<(Project, Scene, EditViewModel)> StartAsync(string name)
    {
        (Project, Scene, EditViewModel) opened = await TestShell.OpenNewSceneAsync(name);
        await StartHostAsync();
        return opened;
    }

    private async Task StartHostAsync()
    {
        _host = new AgentHostEndpoint(TestShell.Project, TestShell.Editor, new AiAgentConfig());
        await _host.StartAsync();
        _client = await ConnectAsync(_host);
    }

    private async Task<ModelContextProtocol.Protocol.CallToolResult> CallAsync(string tool, Scene scene, params (string Name, object? Value)[] arguments)
        => await _client.CallToolAsync(tool, new Dictionary<string, object?>(
            arguments.Select(argument => KeyValuePair.Create(argument.Name, argument.Value)))
        { ["sceneId"] = scene.Id.Value.ToString() });
}
