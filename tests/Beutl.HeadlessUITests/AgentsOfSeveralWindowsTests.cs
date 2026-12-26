using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using ModelContextProtocol.Client;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

// Each main window has agents and a live MCP instance of its own. They work on the projects of that window, whichever one the
// user is in, and end with it (#5304).
[TestFixture, NonParallelizable]
public sealed class AgentsOfSeveralWindowsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [AvaloniaTest]
    public async Task An_agent_edits_and_holds_the_project_of_its_own_window_and_ends_with_that_window()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, asInApp: true);
        (MainViewModel other, MainViewModel own) = (windows[0], windows[1]);
        Scene otherScene = await OpenProjectAsync(other, "other"),
            ownScene = await OpenProjectAsync(own, "own");
        // Like the agents of the app, it reaches every window through one server, and is told which one is its own.
        await using McpClient client = await ConnectAsync(other.AgentHostEndpoint);
        TaskCompletionSource edited = new(),
            canceled = new();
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
        var host = new BeutlAgentWorkspaceHost(runtime, own.AgentHostEndpoint, config, home);
        host.ThreadSessions.BeginProjectActivity = own.EditorService
            .AgentWorkspaceHost!
            .ThreadSessions
            .BeginProjectActivity;
        own.EditorService.AgentWorkspaceHost = host;
        using AgentTabViewModel tab = host.CreateWorkspace(TwoMainWindows.EditorOf(own))!;
        await tab.InitializeAsync();
        tab.Prompt = "Rename the scene";
        Task turn = tab.SendAsync();
        windows.GoTo(other);

        await edited.Task.WaitAsync(s_timeout);
        Assert.Multiple(() =>
        {
            Assert.That(ownScene.Name.Value, Is.EqualTo("edited"));
            Assert.That(otherScene.Name.Value, Is.EqualTo("other"));
            Assert.That(CountAgents(own), Is.EqualTo(1));
            Assert.That(CountAgents(other), Is.Zero);
        });

        await windows.CloseAsync(own);
        await canceled.Task.WaitAsync(s_timeout);
        await turn.WaitAsync(s_timeout);
        Assert.That(CountAgents(other), Is.Zero);

        async Task WorkAsync(AgentTurnRequest request, CancellationToken token)
        {
            try
            {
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

            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                canceled.SetResult();
            }
        }

        static int CountAgents(MainViewModel window) =>
            window.EditorService.ActiveWorkspace.Value.Activity.CountOf(SessionActivityKind.AgentThread);
    }

    [AvaloniaTest]
    public async Task An_agent_that_asks_for_a_project_of_another_window_learns_the_instance_to_go_on_with()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, asInApp: true);
        (MainViewModel other, MainViewModel own) = (windows[0], windows[1]);
        Scene otherScene = await OpenProjectAsync(other, "other");
        await OpenProjectAsync(own, "own");
        string theirs = other.ProjectService.CurrentProject.Value!.Uri!.LocalPath;
        byte[] content = await File.ReadAllBytesAsync(theirs);
        string instance = other.AgentHostEndpoint.InstanceId;
        await using McpClient client = await ConnectAsync(own.AgentHostEndpoint);
        windows.GoTo(own);

        JsonArray instances = Success(await client.CallToolAsync("list_instances"))["instances"]!.AsArray();
        Assert.That(
            instances.Select(info =>
                (
                    Id: info!["instanceId"]!.GetValue<string>(),
                    Process: info["processId"]!.GetValue<int>(),
                    Project: info["projectName"]?.GetValue<string>()
                )
            ),
            Is.SupersetOf(
                new[]
                {
                    (instance, Environment.ProcessId, "other"),
                    (own.AgentHostEndpoint.InstanceId, Environment.ProcessId, "own"),
                }
            )
        );

        AssertRefused(
            await client.CallToolAsync("open_project", new Dictionary<string, object?> { ["path"] = theirs })
        );
        AssertRefused(
            await client.CallToolAsync(
                "create_project",
                new Dictionary<string, object?>
                {
                    ["path"] = theirs,
                    ["width"] = 64,
                    ["height"] = 64,
                    ["frameRate"] = 30,
                    ["duration"] = "00:00:01",
                    ["confirmOverwrite"] = true,
                }
            )
        );
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllBytes(theirs), Is.EqualTo(content));
            Assert.That(windows.Runtime.LastUsedWindow, Is.SameAs(own), "The user did not ask for the project.");
        });

        JsonObject scenes = Success(
            await client.CallToolAsync("list_scenes", new Dictionary<string, object?> { ["instanceId"] = instance })
        );
        Assert.That(
            scenes["scenes"]!.AsArray().Single()!["sceneId"]!.GetValue<string>(),
            Is.EqualTo($"{otherScene.Id.Value}")
        );

        void AssertRefused(ModelContextProtocol.Protocol.CallToolResult result)
        {
            JsonObject error = Payload(result)["error"]!.AsObject();
            Assert.Multiple(() =>
            {
                Assert.That(error["code"]!.GetValue<string>(), Is.EqualTo("validation_rejected"));
                Assert.That(error["message"]!.GetValue<string>(), Does.Contain("another window").And.Contain(instance));
                Assert.That(error["hint"]!.GetValue<string>(), Does.Contain($"instanceId '{instance}'"));
            });
        }
    }

    // Opens a project in window, whose live MCP instance runs from here on, and returns its scene.
    private static async Task<Scene> OpenProjectAsync(MainViewModel window, string name)
    {
        await TwoMainWindows.OpenProjectAsync(window, TwoMainWindows.WriteProject(name));
        await window.AgentHostEndpoint.StartAsync().WaitAsync(s_timeout);
        return TwoMainWindows.EditorOf(window).Scene;
    }
}
