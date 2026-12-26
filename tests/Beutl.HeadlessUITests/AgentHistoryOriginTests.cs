using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.AgentToolkit.Live;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using ModelContextProtocol.Client;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

// An agent must be able to tell a human's edit from its own, from another thread's, and from another
// MCP client's, after edits crossed the UI thread, an edit session, and the HTTP MCP boundary.
[TestFixture]
[NonParallelizable]
public sealed class AgentHistoryOriginTests
{
    [TearDown]
    public async Task TearDown()
    {
        await TestReset.ResetShellAsync();
    }

    [AvaloniaTest]
    public async Task A_manual_edit_after_an_agent_turn_is_reported_by_read_history()
    {
        (Scene scene, EditViewModel editor, Element element) = await CreateSceneAsync("Manual edit");

        await using AgentHostEndpoint host = CreateEndpoint();
        await host.StartAsync();
        Guid threadId = Guid.NewGuid();
        await using McpClient agentClient = await ConnectAsync(host, threadId);

        Success(await agentClient.CallToolAsync("apply_edit", RetimeArguments(scene, element, 3)));

        Dispatcher.UIThread.Invoke(() =>
        {
            element.Start.Value = MediaTime.FromSeconds(4);
            editor.HistoryManager.Commit("User retime");
        });

        JsonObject state = Success(
            await agentClient.CallToolAsync("read_history", ReadHistoryArguments(scene, sinceLastSelfEdit: true))
        );

        JsonArray entries = state["entries"]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(state["callerOrigin"]!["kind"]!.GetValue<string>(), Is.EqualTo("agent_turn"));
            Assert.That(state["callerOrigin"]!["threadId"]!.GetValue<string>(), Is.EqualTo(threadId.ToString("D")));
            Assert.That(state["hasSelfEditInHistory"]!.GetValue<bool>(), Is.True);
            Assert.That(state["lastSelfEditId"], Is.Not.Null);
            Assert.That(state["hasExternalEditsSinceLastSelfEdit"]!.GetValue<bool>(), Is.True);
            Assert.That(state["externalEditsSinceLastSelfEditCount"]!.GetValue<int>(), Is.EqualTo(1));
            Assert.That(entries, Has.Count.EqualTo(1));
            Assert.That(entries[0]!["name"]!.GetValue<string>(), Is.EqualTo("User retime"));
            Assert.That(entries[0]!["origin"]!["kind"]!.GetValue<string>(), Is.EqualTo("user"));
            JsonArray changes = entries[0]!["changes"]!.AsArray();
            Assert.That(changes, Is.Not.Empty);
            Assert.That(changes.Select(change => change!["kind"]!.GetValue<string>()), Does.Contain("property"));
            Assert.That(
                changes.Select(change => change!["description"]!.GetValue<string>() ?? string.Empty),
                Has.Some.Matches<string?>(description => description?.Contains("Start") == true)
            );
        });
    }

    [AvaloniaTest]
    public async Task An_external_mcp_client_is_not_attributed_to_the_user()
    {
        (Scene scene, EditViewModel editor, Element element) = await CreateSceneAsync("External client");

        await using AgentHostEndpoint host = CreateEndpoint();
        await host.StartAsync();
        Guid threadId = Guid.NewGuid();
        await using McpClient agentClient = await ConnectAsync(host, threadId);
        await using McpClient externalClient = await ConnectAsync(
            host.EndpointUri!,
            host.Token,
            extraHeaders: new Dictionary<string, string>
            {
                [AgentHostPeerClient.AgentClientIdHeader] = "desktop-1",
                [AgentHostPeerClient.AgentClientNameHeader] = "Claude Desktop",
            }
        );

        Success(await agentClient.CallToolAsync("apply_edit", RetimeArguments(scene, element, 2)));
        Success(
            await externalClient.CallToolAsync("apply_edit", RenameArguments(scene, "Renamed by the external client"))
        );

        JsonObject agentView = Success(await agentClient.CallToolAsync("read_history", Target(scene)));
        JsonObject externalEdit = agentView["entries"]!
            .AsArray()
            .Select(entry => entry!.AsObject())
            .Single(entry => entry["origin"]!["kind"]!.GetValue<string>() == "external_mcp");
        Assert.Multiple(() =>
        {
            Assert.That(externalEdit["origin"]!["kind"]!.GetValue<string>(), Is.EqualTo("external_mcp"));
            Assert.That(externalEdit["origin"]!["clientId"]!.GetValue<string>(), Is.EqualTo("desktop-1"));
            Assert.That(externalEdit["origin"]!["clientName"]!.GetValue<string>(), Is.EqualTo("Claude Desktop"));
            Assert.That(
                agentView["externalEditsSinceLastSelfEditCount"]!.GetValue<int>(),
                Is.EqualTo(1),
                "The agent counts the other client as an outside edit."
            );
        });

        Dispatcher.UIThread.Invoke(() =>
        {
            scene.Name.Value = "Renamed by the user";
            editor.HistoryManager.Commit("User rename");
        });

        JsonObject externalView = Success(
            await externalClient.CallToolAsync("read_history", ReadHistoryArguments(scene, sinceLastSelfEdit: true))
        );
        JsonArray externalEntries = externalView["entries"]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(externalView["callerOrigin"]!["kind"]!.GetValue<string>(), Is.EqualTo("external_mcp"));
            Assert.That(externalEntries, Has.Count.EqualTo(1));
            Assert.That(externalEntries[0]!["origin"]!["kind"]!.GetValue<string>(), Is.EqualTo("user"));
            Assert.That(
                externalEntries[0]!["changes"],
                Is.Not.Null,
                "Since-last-self-edit reads include change details by default."
            );
            Assert.That(externalView["externalEditsSinceLastSelfEditCount"]!.GetValue<int>(), Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task A_queued_agent_edit_keeps_its_origin_after_the_user_finishes_a_gesture()
    {
        (_, EditViewModel editor, _) = await CreateSceneAsync("Queued edit");
        var binding = new EditViewModelLiveBinding(editor);
        Guid threadId = Guid.NewGuid();
        var origin = HistoryOrigin.ForAgentTurn(threadId, Guid.NewGuid());

        EditSession gesture = editor.HistoryManager.BeginEdit("User drag");
        using (gesture.Enter())
            editor.Scene.Name.Value = "Renamed while dragging";

        Task agentEdit = Task.Run(() =>
        {
            using (HistoryOriginScope.Enter(origin))
            {
                binding
                    .ExecuteHistoryMutationAsync(
                        _ => false,
                        history =>
                        {
                            history.ExecuteInTransaction(
                                () => editor.Scene.Name.Value = "Renamed by the agent",
                                "Agent rename"
                            );
                            return 0;
                        },
                        cancellationToken: CancellationToken.None,
                        sessionWait: TimeSpan.FromSeconds(10)
                    )
                    .AsTask()
                    .GetAwaiter()
                    .GetResult();
            }
        });

        await HeadlessTestHelpers.WaitUntilAsync(
            () => Dispatcher.UIThread.Invoke(() => editor.HistoryManager.QueuedEditCount > 0),
            message: "The agent edit never queued behind the user's gesture."
        );
        Dispatcher.UIThread.Invoke(gesture.Complete);
        await agentEdit;

        HistoryTransaction[] transactions = Dispatcher.UIThread.Invoke(() =>
            editor.HistoryManager.GetUndoTransactionsSnapshot()
        );
        HistoryTransaction gestureTransaction = transactions[^2];
        HistoryTransaction agentTransaction = transactions[^1];
        Assert.Multiple(() =>
        {
            Assert.That(gestureTransaction.DisplayName, Is.EqualTo("User drag"));
            Assert.That(gestureTransaction.Origin.Kind, Is.EqualTo(HistoryOriginKind.User));
            Assert.That(agentTransaction.DisplayName, Is.EqualTo("Agent rename"));
            Assert.That(
                agentTransaction.Origin.Kind,
                Is.EqualTo(HistoryOriginKind.AgentTurn),
                "The drained edit must stay the agent's; the user's gesture keeps its own entry."
            );
            Assert.That(agentTransaction.Origin.ThreadId, Is.EqualTo(threadId));
            Assert.That(agentTransaction.Origin.TurnId, Is.EqualTo(origin.TurnId));
        });
    }

    [AvaloniaTest]
    public async Task Capture_context_reports_manual_edits_since_the_last_turn()
    {
        (Scene scene, EditViewModel editor, Element element) = await CreateSceneAsync("Context edits");
        await using AgentHostEndpoint endpoint = CreateEndpoint();
        (BeutlAgentWorkspaceHost workspace, AgentTabTestBridge bridge, AgentRuntimeManager runtime) = CreateWorkspace(
            endpoint
        );
        await using var ownedRuntime = runtime;
        var provider = workspace.GetProviders().Single(item => item.Id == "codex");
        string projectPath = scene.FindHierarchicalParent<Project>()!.Uri!.LocalPath;
        var thread = await runtime.CreateThreadAsync(
            projectPath,
            provider,
            "Context edits",
            workspace.DefaultPermissionMode
        );
        AgentContextSnapshot? observed = null;
        bridge.Script = (request, _) =>
        {
            observed = request.Context;
            return Task.CompletedTask;
        };
        var callbacks = new AgentTurnCallbacks(
            _ => { },
            (_, _) => Task.FromResult(AgentPermissionDecision.RejectOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>())
        );

        await workspace.RunTurnAsync(
            editor,
            projectPath,
            provider,
            new AgentTurnRequest(thread.Id, Guid.NewGuid(), "First"),
            callbacks,
            CancellationToken.None
        );
        Assert.Multiple(() =>
        {
            Assert.That(
                observed!.EditsSinceLastTurn,
                Is.Null,
                "The first turn has no earlier edit to compare against."
            );
            Assert.That(observed.UndoneSelfEditsCount, Is.Null);
        });

        using (HistoryOriginScope.Enter(HistoryOrigin.ForAgentTurn(thread.Id)))
        {
            editor.HistoryManager.ExecuteInTransaction(
                () => element.Start.Value = MediaTime.FromSeconds(2),
                "Agent retime"
            );
        }

        element.Length.Value = MediaTime.FromSeconds(3);
        editor.HistoryManager.Commit("User length edit");

        await workspace.RunTurnAsync(
            editor,
            projectPath,
            provider,
            new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Second"),
            callbacks,
            CancellationToken.None
        );
        Assert.Multiple(() =>
        {
            Assert.That(observed!.EditsSinceLastTurn, Has.Count.EqualTo(1));
            Assert.That(observed.EditsSinceLastTurn![0].Name, Is.EqualTo("User length edit"));
            Assert.That(observed.EditsSinceLastTurn[0].OriginKind, Is.EqualTo("user"));
            Assert.That(observed.EditsSinceLastTurn[0].Changes, Is.Not.Empty);
            Assert.That(
                observed.EditsSinceLastTurn[0].Changes,
                Has.Some.Matches<string>(change => change?.Contains("Length") == true)
            );
            Assert.That(observed.UndoneSelfEditsCount, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task Capture_context_reports_undone_self_edits()
    {
        (Scene scene, EditViewModel editor, _) = await CreateSceneAsync("Undone self edit");
        await using AgentHostEndpoint endpoint = CreateEndpoint();
        (BeutlAgentWorkspaceHost workspace, AgentTabTestBridge bridge, AgentRuntimeManager runtime) = CreateWorkspace(
            endpoint
        );
        await using var ownedRuntime = runtime;
        var provider = workspace.GetProviders().Single(item => item.Id == "codex");
        string projectPath = scene.FindHierarchicalParent<Project>()!.Uri!.LocalPath;
        var thread = await runtime.CreateThreadAsync(projectPath, provider, "Undone", workspace.DefaultPermissionMode);
        AgentContextSnapshot? observed = null;
        bridge.Script = (request, _) =>
        {
            observed = request.Context;
            return Task.CompletedTask;
        };
        var callbacks = new AgentTurnCallbacks(
            _ => { },
            (_, _) => Task.FromResult(AgentPermissionDecision.RejectOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>())
        );

        using (HistoryOriginScope.Enter(HistoryOrigin.ForAgentTurn(thread.Id)))
        {
            editor.HistoryManager.ExecuteInTransaction(() => scene.Name.Value = "Renamed by the agent", "Agent rename");
        }
        Assert.That(editor.HistoryManager.Undo(), Is.True, "The user undid the agent's edit.");

        await workspace.RunTurnAsync(
            editor,
            projectPath,
            provider,
            new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Next"),
            callbacks,
            CancellationToken.None
        );

        Assert.Multiple(() =>
        {
            Assert.That(observed!.UndoneSelfEditsCount, Is.EqualTo(1));
            Assert.That(
                observed.EditsSinceLastTurn,
                Is.Null,
                "With the agent's edit undone there is no self anchor; unrelated older history must not be listed."
            );
        });
    }

    [AvaloniaTest]
    public async Task Capture_context_reports_pending_user_edits_without_committing_them()
    {
        (Scene scene, EditViewModel editor, Element element) = await CreateSceneAsync("Pending edits");
        await using AgentHostEndpoint endpoint = CreateEndpoint();
        (BeutlAgentWorkspaceHost workspace, AgentTabTestBridge bridge, AgentRuntimeManager runtime) = CreateWorkspace(
            endpoint
        );
        await using var ownedRuntime = runtime;
        var provider = workspace.GetProviders().Single(item => item.Id == "codex");
        string projectPath = scene.FindHierarchicalParent<Project>()!.Uri!.LocalPath;
        var thread = await runtime.CreateThreadAsync(projectPath, provider, "Pending", workspace.DefaultPermissionMode);
        AgentContextSnapshot? observed = null;
        bridge.Script = (request, _) =>
        {
            observed = request.Context;
            return Task.CompletedTask;
        };
        var callbacks = new AgentTurnCallbacks(
            _ => { },
            (_, _) => Task.FromResult(AgentPermissionDecision.RejectOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>())
        );

        await workspace.RunTurnAsync(
            editor,
            projectPath,
            provider,
            new AgentTurnRequest(thread.Id, Guid.NewGuid(), "First"),
            callbacks,
            CancellationToken.None
        );

        using (HistoryOriginScope.Enter(HistoryOrigin.ForAgentTurn(thread.Id)))
        {
            editor.HistoryManager.ExecuteInTransaction(
                () => element.Start.Value = MediaTime.FromSeconds(2),
                "Agent retime"
            );
        }

        // A user edit still waiting for its debounce, then a gesture that is still open.
        element.Length.Value = MediaTime.FromSeconds(3);
        EditSession gesture = editor.HistoryManager.BeginEdit("User drag");
        using (gesture.Enter())
            element.Start.Value = MediaTime.FromSeconds(1);
        int undoCountBefore = editor.HistoryManager.UndoCount;

        try
        {
            await workspace.RunTurnAsync(
                editor,
                projectPath,
                provider,
                new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Second"),
                callbacks,
                CancellationToken.None
            );

            Assert.Multiple(() =>
            {
                IReadOnlyList<AgentManualEditSummary> edits = observed!.EditsSinceLastTurn!;
                Assert.That(
                    edits,
                    Has.Count.EqualTo(2),
                    "The waiting edit and the open gesture are both outside the agent's last edit."
                );
                Assert.That(edits.Select(edit => edit.OriginKind), Is.All.EqualTo("user"));
                Assert.That(edits[0].Changes, Has.Some.Matches<string>(change => change?.Contains("Length") == true));
                Assert.That(edits[1].Name, Is.EqualTo("Pending edit"), "An uncommitted transaction has no name yet.");
                Assert.That(edits[1].Changes, Has.Some.Matches<string>(change => change?.Contains("Start") == true));
                Assert.That(
                    editor.HistoryManager.IsEditing,
                    Is.True,
                    "Reading the context must not complete the open gesture."
                );
                Assert.That(
                    editor.HistoryManager.UndoCount,
                    Is.EqualTo(undoCountBefore),
                    "Reading the context must not commit the pending edits."
                );
            });
        }
        finally
        {
            gesture.Complete();
        }
    }

    [AvaloniaTest]
    public async Task Capture_context_reports_a_manual_edit_that_replaced_an_undone_agent_edit()
    {
        (Scene scene, EditViewModel editor, Element element) = await CreateSceneAsync("Replaced self edit");
        Assert.That(
            editor.HistoryManager.GetUndoTransactionsSnapshot().Single().DisplayName,
            Is.EqualTo("Set up the scene"),
            "The user's earlier edit predates the agent's work."
        );
        await using AgentHostEndpoint endpoint = CreateEndpoint();
        await endpoint.StartAsync();
        (BeutlAgentWorkspaceHost workspace, AgentTabTestBridge bridge, AgentRuntimeManager runtime) = CreateWorkspace(
            endpoint
        );
        await using var ownedRuntime = runtime;
        var provider = workspace.GetProviders().Single(item => item.Id == "codex");
        string projectPath = scene.FindHierarchicalParent<Project>()!.Uri!.LocalPath;
        var thread = await runtime.CreateThreadAsync(
            projectPath,
            provider,
            "Replaced",
            workspace.DefaultPermissionMode
        );
        AgentContextSnapshot? observed = null;
        bool firstTurn = true;
        bridge.Script = async (request, cancellationToken) =>
        {
            observed = request.Context;
            if (!firstTurn)
                return;

            firstTurn = false;
            await using McpClient agentClient = await ConnectAsync(endpoint.EndpointUri!, endpoint.Token, thread.Id);
            Success(
                await agentClient.CallToolAsync(
                    "apply_edit",
                    RetimeArguments(scene, element, 2),
                    cancellationToken: cancellationToken
                )
            );
        };
        var callbacks = new AgentTurnCallbacks(
            _ => { },
            (_, _) => Task.FromResult(AgentPermissionDecision.RejectOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>())
        );

        await workspace.RunTurnAsync(
            editor,
            projectPath,
            provider,
            new AgentTurnRequest(thread.Id, Guid.NewGuid(), "First"),
            callbacks,
            CancellationToken.None
        );
        Assert.That(
            editor.HistoryManager.GetUndoTransactionsSnapshot()[^1].Origin.Kind,
            Is.EqualTo(HistoryOriginKind.AgentTurn)
        );

        Assert.That(editor.HistoryManager.Undo(), Is.True, "The user undid the agent's edit.");
        element.Length.Value = MediaTime.FromSeconds(3);
        editor.HistoryManager.Commit("User length edit");

        await workspace.RunTurnAsync(
            editor,
            projectPath,
            provider,
            new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Second"),
            callbacks,
            CancellationToken.None
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                observed!.EditsSinceLastTurn,
                Has.Count.EqualTo(1),
                "Only the branch that replaced the undone turn is outside work; older edits that predate the agent's last edit are not."
            );
            Assert.That(observed.EditsSinceLastTurn![0].Name, Is.EqualTo("User length edit"));
            Assert.That(observed.EditsSinceLastTurn[0].OriginKind, Is.EqualTo("user"));
            Assert.That(
                observed.EditsSinceLastTurn[0].Changes,
                Has.Some.Matches<string>(change => change?.Contains("Length") == true)
            );
            Assert.That(
                observed.UndoneSelfEditsCount,
                Is.Null,
                "The new manual edit cleared the redo stack, so only the branch remains."
            );
        });
    }

    private static async Task<(Scene Scene, EditViewModel Editor, Element Element)> CreateSceneAsync(string name)
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            name,
            640,
            480,
            24,
            duration: MediaTime.FromSeconds(5)
        );
        var element = new Element
        {
            Name = { Value = "Title" },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(2) },
        };
        scene.Children.Add(element);
        editor.HistoryManager.Commit("Set up the scene");
        return (scene, editor, element);
    }

    private static (
        BeutlAgentWorkspaceHost Workspace,
        AgentTabTestBridge Bridge,
        AgentRuntimeManager Runtime
    ) CreateWorkspace(AgentHostEndpoint endpoint)
    {
        string home = BeutlHomeIsolation.CurrentHome!;
        var bridge = new AgentTabTestBridge();
        var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(home));
        var workspace = new BeutlAgentWorkspaceHost(
            runtime,
            endpoint,
            new AiAgentConfig { CodexExecutablePath = { Value = Environment.ProcessPath! } },
            home
        );
        return (workspace, bridge, runtime);
    }

    private static AgentHostEndpoint CreateEndpoint() =>
        new(
            TestShell.Project,
            TestShell.Editor,
            AvailablePort(),
            "test-token",
            registryDirectory: Path.Combine(
                BeutlHomeIsolation.CurrentHome!,
                "agent-history-origin-" + Guid.NewGuid().ToString("N")
            )
        );

    private static Dictionary<string, object?> RetimeArguments(Scene scene, Element element, double seconds) =>
        new()
        {
            ["sceneId"] = scene.Id.Value.ToString("D"),
            ["schemaVersion"] = "1",
            ["patch"] = new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = element.Id.Value.ToString("D"),
                        [nameof(Element.Start)] = MediaTime.FromSeconds(seconds).ToTimeSpan().ToString("c"),
                    }
                ),
            },
        };

    private static Dictionary<string, object?> RenameArguments(Scene scene, string name) =>
        new()
        {
            ["sceneId"] = scene.Id.Value.ToString("D"),
            ["schemaVersion"] = "1",
            ["patch"] = new JsonObject { ["Name"] = name },
        };

    private static Dictionary<string, object?> Target(Scene scene) =>
        new() { ["sceneId"] = scene.Id.Value.ToString("D") };

    private static Dictionary<string, object?> ReadHistoryArguments(Scene scene, bool sinceLastSelfEdit)
    {
        Dictionary<string, object?> arguments = Target(scene);
        arguments["sinceLastSelfEdit"] = sinceLastSelfEdit;
        return arguments;
    }
}
