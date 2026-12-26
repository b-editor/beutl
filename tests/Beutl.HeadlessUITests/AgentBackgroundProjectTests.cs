using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using ModelContextProtocol.Client;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

// Agents work on every project loaded in their window, the one it shows and those it keeps in the background, and never
// switch the project the user sees (#4939).
[TestFixture, NonParallelizable]
public sealed class AgentBackgroundProjectTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    // The case that made an agent save a project's files behind the editor: its thread was still at work when the user
    // opened another project in the same window.
    [AvaloniaTest]
    public async Task A_thread_goes_on_editing_its_project_after_the_user_opens_another_one()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, asInApp: true);
        MainViewModel window = windows[0];
        string ownFile = TwoMainWindows.WriteProject("own");
        ProjectSession own = await TwoMainWindows.OpenProjectAsync(window, ownFile);
        await window.AgentHostEndpoint.StartAsync().WaitAsync(s_timeout);
        EditViewModel ownEditor = TwoMainWindows.EditorOf(window);
        await using McpClient client = await ConnectAsync(window.AgentHostEndpoint);
        TaskCompletionSource switched = new(),
            edited = new();
        var bridge = new AgentTabTestBridge { Script = WorkAsync };
        string home = TestShell.NewWorkspace($"agent-home-{Guid.NewGuid():N}");
        var config = new AiAgentConfig
        {
            StdioCommand = { Value = "test-mcp" },
            CodexExecutablePath = { Value = Environment.ProcessPath! },
            DefaultRuntimeProviderId = { Value = "codex" },
        };
        await using var runtime = new AgentRuntimeManager(
            bridge,
            new AgentThreadStore(home),
            new AgentBinaryLocator(probeVersions: false)
        );
        var host = new BeutlAgentWorkspaceHost(runtime, window.AgentHostEndpoint, config, home);
        host.ThreadSessions.BeginProjectActivity = window
            .EditorService
            .AgentWorkspaceHost!
            .ThreadSessions
            .BeginProjectActivity;
        window.EditorService.AgentWorkspaceHost = host;
        using AgentTabViewModel tab = host.CreateWorkspace(ownEditor)!;
        await tab.InitializeAsync();
        tab.Prompt = "Rename the scene";
        Task turn = tab.SendAsync();

        ProjectSession other = await TwoMainWindows.OpenProjectAsync(window, TwoMainWindows.WriteProject("other"));
        EditorTabItem? shownTab = window.EditorService.SelectedTabItem.Value;
        switched.SetResult();
        await edited.Task.WaitAsync(s_timeout);
        await turn.WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(ownEditor.Scene.Name.Value, Is.EqualTo("edited"));
            Assert.That(ownEditor.HasUnsavedSceneChanges, Is.True);
            Assert.That(window.ProjectService.CurrentProject.Value, Is.SameAs(other.Project));
            Assert.That(window.EditorService.SelectedTabItem.Value, Is.SameAs(shownTab));
            Assert.That(window.EditorService.HasInactiveTabs(own.Project), Is.True);
        });

        // Back in its project, the user finds the edit in the editor that made it, with its history.
        await TwoMainWindows.OpenProjectAsync(window, ownFile);
        Assert.Multiple(() =>
        {
            Assert.That(TwoMainWindows.EditorOf(window), Is.SameAs(ownEditor));
            Assert.That(ownEditor.Scene.Name.Value, Is.EqualTo("edited"));
            Assert.That(ownEditor.HistoryManager.CanUndo, Is.True);
        });

        async Task WorkAsync(AgentTurnRequest request, CancellationToken token)
        {
            try
            {
                await switched.Task.WaitAsync(token);
                Success(
                    await client.CallToolAsync(
                        "apply_edit",
                        new Dictionary<string, object?>
                        {
                            ["instanceId"] = request.Context!.InstanceId,
                            ["sceneId"] = request.Context.SceneId,
                            ["schemaVersion"] = "1",
                            ["patch"] = new JsonObject { ["Id"] = request.Context.SceneId, ["Name"] = "edited" },
                        },
                        cancellationToken: token
                    )
                );
                edited.SetResult();
            }
            catch (Exception ex)
            {
                edited.TrySetException(ex);
            }
        }
    }

    // A turn goes on while the user keeps its project in the background, and stops once they close the project, as it does
    // when the window closes. Its thread keeps a note of why (#5490).
    [AvaloniaTest]
    public async Task A_thread_stops_its_turn_when_the_user_closes_its_project()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, asInApp: true);
        MainViewModel window = windows[0];
        string ownFile = TwoMainWindows.WriteProject("closed");
        ProjectSession own = await TwoMainWindows.OpenProjectAsync(window, ownFile);
        await window.AgentHostEndpoint.StartAsync().WaitAsync(s_timeout);
        EditViewModel ownEditor = TwoMainWindows.EditorOf(window);
        TaskCompletionSource started = new(),
            stopped = new();
        var bridge = new AgentTabTestBridge { Script = WorkAsync };
        string home = TestShell.NewWorkspace($"agent-home-{Guid.NewGuid():N}");
        var config = new AiAgentConfig
        {
            StdioCommand = { Value = "test-mcp" },
            CodexExecutablePath = { Value = Environment.ProcessPath! },
            DefaultRuntimeProviderId = { Value = "codex" },
        };
        await using var runtime = new AgentRuntimeManager(
            bridge,
            new AgentThreadStore(home),
            new AgentBinaryLocator(probeVersions: false)
        );
        var host = new BeutlAgentWorkspaceHost(runtime, window.AgentHostEndpoint, config, home);
        host.ThreadSessions.BeginProjectActivity = window
            .EditorService
            .AgentWorkspaceHost!
            .ThreadSessions
            .BeginProjectActivity;
        window.EditorService.AgentWorkspaceHost = host;
        using AgentTabViewModel tab = host.CreateWorkspace(ownEditor)!;
        await tab.InitializeAsync();
        tab.Prompt = "Work until stopped";
        Task turn = tab.SendAsync();
        await started.Task.WaitAsync(s_timeout);

        await TwoMainWindows.OpenProjectAsync(window, TwoMainWindows.WriteProject("shown"));
        HeadlessTestHelpers.Settle();
        Assert.That(
            host.ThreadSessions.ForProject(ownFile).RunningCount,
            Is.EqualTo(1),
            "Kept in the background, the project's turn goes on."
        );

        Assert.That(
            await window.ProjectService.TryCloseProjectAsync(
                own.Project,
                ProjectService.ProjectCloseIntent.SaveChanges
            ),
            Is.True
        );
        await stopped.Task.WaitAsync(s_timeout);
        await turn.WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();
        // The reason is stored in order with the runtime's events, after the stopped turn's own have been saved and
        // compacted, so it is read in that order too.
        IReadOnlyList<AgentTimelineEvent> timeline;
        using (
            AgentThreadObservation saved = await runtime.ObserveThreadAsync(ownFile, tab.SelectedThread!.Id, _ => { })
        )
            timeline = saved.Stored;

        Assert.Multiple(() =>
        {
            Assert.That(host.ThreadSessions.ForProject(ownFile).RunningCount, Is.Zero);
            Assert.That(timeline.OfType<AgentTurnCancelled>(), Is.Not.Empty);
            // Outside the stopped turn, whose own entries fold away once it ends.
            Assert.That(
                timeline
                    .OfType<AgentErrorNotice>()
                    .Where(notice => notice.TurnId is null)
                    .Select(notice => notice.Message),
                Does.Contain(AgentStrings.TurnStoppedProjectLeft)
            );
        });

        async Task WorkAsync(AgentTurnRequest request, CancellationToken token)
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException)
            {
                stopped.TrySetResult();
                throw;
            }
        }
    }

    [AvaloniaTest]
    public async Task Discovery_lists_every_loaded_project_and_the_scenes_of_each()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, asInApp: true);
        MainViewModel window = windows[0];
        string backgroundFile = TwoMainWindows.WriteProject("background");
        string shownFile = TwoMainWindows.WriteProject("shown");
        ProjectSession background = await TwoMainWindows.OpenProjectAsync(window, backgroundFile);
        Scene backgroundScene = TwoMainWindows.EditorOf(window).Scene;
        await TwoMainWindows.OpenProjectAsync(window, shownFile);
        Scene shownScene = TwoMainWindows.EditorOf(window).Scene;
        await window.AgentHostEndpoint.StartAsync().WaitAsync(s_timeout);
        await using McpClient client = await ConnectAsync(window.AgentHostEndpoint);

        JsonObject instance = Success(await client.CallToolAsync("list_instances"))["instances"]!
            .AsArray()
            .Single(info => info!["instanceId"]!.GetValue<string>() == window.AgentHostEndpoint.InstanceId)!
            .AsObject();
        JsonObject scenes = Success(await client.CallToolAsync("list_scenes"));

        Assert.Multiple(() =>
        {
            Assert.That(instance["projectPath"]!.GetValue<string>(), Is.EqualTo(shownFile));
            Assert.That(
                instance["projects"]!
                    .AsArray()
                    .Select(project =>
                        (Path: project!["projectPath"]!.GetValue<string>(), Shown: project["shown"]!.GetValue<bool>())
                    ),
                Is.EquivalentTo(new[] { (backgroundFile, false), (shownFile, true) })
            );
            Assert.That(scenes["projectPath"]!.GetValue<string>(), Is.EqualTo(shownFile));
            Assert.That(
                scenes["scenes"]!
                    .AsArray()
                    .Select(scene =>
                        (
                            Id: scene!["sceneId"]!.GetValue<string>(),
                            Path: scene["projectPath"]!.GetValue<string>(),
                            Shown: scene["projectShown"]!.GetValue<bool>()
                        )
                    ),
                Is.EqualTo(
                    new[]
                    {
                        (shownScene.Id.Value.ToString(), shownFile, true),
                        (backgroundScene.Id.Value.ToString(), backgroundFile, false),
                    }
                )
            );
            Assert.That(window.ProjectService.Sessions.Find(backgroundFile), Is.SameAs(background));
        });
    }

    // An agent may rewrite a loaded project's files with its own tools. reload_from_disk then brings the copy the editor
    // holds up to date, for a project kept in the background too, without showing it; a scene whose files did not change
    // is left as it is. The copy then holds what the files do, so a save writes over them without asking (#5491).
    [AvaloniaTest]
    public async Task A_project_kept_in_the_background_reads_again_the_files_an_agent_wrote_itself()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, asInApp: true);
        MainViewModel window = windows[0];
        await TwoMainWindows.OpenProjectAsync(window, TwoMainWindows.WriteProject("written"));
        EditViewModel writtenEditor = TwoMainWindows.EditorOf(window);
        Scene written = writtenEditor.Scene;
        ProjectSession shown = await TwoMainWindows.OpenProjectAsync(window, TwoMainWindows.WriteProject("shown"));
        Scene untouched = TwoMainWindows.EditorOf(window).Scene;
        await window.AgentHostEndpoint.StartAsync().WaitAsync(s_timeout);
        await using McpClient client = await ConnectAsync(window.AgentHostEndpoint);

        string file = written.Uri!.LocalPath;
        JsonObject json = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        json["Name"] = "written-by-the-agent";
        File.WriteAllText(file, json.ToJsonString());

        JsonObject reloaded = Success(
            await client.CallToolAsync(
                "reload_from_disk",
                new Dictionary<string, object?> { ["sceneId"] = written.Id.Value.ToString() }
            )
        );
        JsonObject unchanged = Success(
            await client.CallToolAsync(
                "reload_from_disk",
                new Dictionary<string, object?> { ["sceneId"] = untouched.Id.Value.ToString() }
            )
        );
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(written.Name.Value, Is.EqualTo("written-by-the-agent"));
            Assert.That(reloaded["changeCount"]!.GetValue<int>(), Is.EqualTo(1));
            Assert.That(unchanged["changeCount"]!.GetValue<int>(), Is.Zero);
            Assert.That(window.ProjectService.CurrentProject.Value, Is.SameAs(shown.Project));
        });
        Assert.That(await writtenEditor.SaveAsync(), Is.True);
    }
}
