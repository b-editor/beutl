using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.AgentToolkit.Installation;
using Beutl.AgentToolkit.Live;
using Beutl.AgentToolkit.Sessions;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.SettingsPages;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class BeutlAgentWorkspaceHostTests
{
    [AvaloniaTest]
    public async Task RuntimeSettingsChangedCarriesTheTabsSettingsAndTheSettingsPagesRecheck()
    {
        string home = BeutlHomeIsolation.CurrentHome!;
        var config = new AiAgentConfig();
        await using var endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor,
            AgentHostTestHelpers.AvailablePort(), "runtime-settings-token",
            registryDirectory: Path.Combine(home, "runtime-settings-endpoint"));
        await using var runtime = new AgentRuntimeManager(new AgentTabTestBridge(), new AgentThreadStore(home));
        var workspace = new BeutlAgentWorkspaceHost(runtime, endpoint, config, home);
        var changes = new List<string?>();
        EventHandler<PropertyChangedEventArgs> record = (_, args) => changes.Add(args.PropertyName);
        workspace.RuntimeSettingsChanged += record;
        using var settings = new AiAgentSettingsPageViewModel(config, workspace.RefreshProviders);

        config.EnableNotifications.Value = false;
        config.SuggestNextMessage.Value = true;
        config.FollowLiveMcpEdits.Value = true;
        settings.RuntimeSettings.RecheckProviders.Execute();
        await settings.RuntimeSettings.PendingProbe;
        workspace.RuntimeSettingsChanged -= record;
        config.EnableNotificationSound.Value = false;

        Assert.That(changes, Is.EqualTo(new string?[] { nameof(AiAgentConfig.EnableNotifications), nameof(AiAgentConfig.SuggestNextMessage), null }));
    }

    [AvaloniaTest]
    public async Task ATabOfAProjectTakesTheThreadsOfItsSceneEditedAlone()
    {
        await TestReset.ResetShellAsync();
        string home = TestShell.NewWorkspace($"agent-lone-scene-{Guid.NewGuid():N}");
        var config = new AiAgentConfig { StdioCommand = { Value = "test-mcp" } };
        try
        {
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("agent-lone-scene");
            string scene = editor.Scene.Uri!.LocalPath;
            string project = TestShell.Project.CurrentProject.Value!.Uri!.LocalPath;
            await using var endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor,
                AgentHostTestHelpers.AvailablePort(), "lone-scene-token",
                registryDirectory: Path.Combine(home, "lone-scene-endpoint"));
            await using var runtime = new AgentRuntimeManager(new AgentTabTestBridge(), new AgentThreadStore(home));
            var workspace = new BeutlAgentWorkspaceHost(runtime, endpoint, config, home);
            // What a tab of the scene opened with no project keeps it under.
            var thread = await runtime.CreateThreadAsync(scene, workspace.GetProviders()[1], "Alone", AgentPermissionMode.Auto);
            Assert.That(await runtime.ListThreadsAsync(project), Is.Empty);

            using var tab = workspace.CreateWorkspace(editor)!;

            Assert.That((await runtime.ListThreadsAsync(project)).Select(item => item.Id), Is.EqualTo(new[] { thread.Id }));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task OpenTabsRefreshProvidersAndApplyDefaultsToNewThreads()
    {
        var (project, _, editor) = await TestShell.OpenNewSceneAsync("Agent Settings", 720, 480, 24,
            duration: MediaTime.FromSeconds(6));
        string home = BeutlHomeIsolation.CurrentHome!;
        string missingCommand = Path.Combine(home, "missing-agent-executable");
        var config = new AiAgentConfig
        {
            ClaudeCodeExecutablePath = { Value = missingCommand },
            CodexExecutablePath = { Value = missingCommand },
            DefaultRuntimeProviderId = { Value = "codex" },
            StdioCommand = { Value = "test-mcp" }
        };
        await using var endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor,
            AgentHostTestHelpers.AvailablePort(), "stage3-test-token",
            registryDirectory: Path.Combine(home, "stage3-endpoint"));
        var bridge = new AgentTabTestBridge();
        await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(home));
        var workspace = new BeutlAgentWorkspaceHost(runtime, endpoint, config, home);
        using var settings = new AiAgentSettingsPageViewModel(config);
        using var left = workspace.CreateWorkspace(editor)!;
        using var right = workspace.CreateWorkspace(editor)!;
        await Task.WhenAll(left.InitializeAsync(), right.InitializeAsync());
        Assert.That(left.SelectedProvider?.IsAvailable == true, Is.False);

        settings.RuntimeSettings.CodexExecutablePath.Value = Environment.ProcessPath!;
        await HeadlessTestHelpers.WaitUntilAsync(
            () => left.SelectedProvider?.IsAvailable == true && right.SelectedProvider?.IsAvailable == true);

        var lockedThread = await runtime.CreateThreadAsync(project.Uri!.LocalPath, workspace.GetProviders()[1],
            "Existing conversation", AgentPermissionMode.Supervised, "previous-model");
        await left.SelectThreadAsync(lockedThread);
        settings.RuntimeSettings.NewProvider.Name.Value = "Local ACP";
        settings.RuntimeSettings.NewProvider.Command.Value = Environment.ProcessPath!;
        settings.RuntimeSettings.AddProvider.Execute();
        config.DefaultRuntimeProviderId.Value = "local-acp";
        settings.RuntimeSettings.DefaultPermission.Value = settings.RuntimeSettings.PermissionChoices.Single(p => p.Mode == AgentPermissionMode.AutoAcceptEdits);
        config.DefaultModel.Value = "new-model";
        await HeadlessTestHelpers.WaitUntilAsync(() => left.Providers.Any(p => p.Descriptor.Id == "local-acp" && p.IsAvailable)
            && right.SelectedProvider?.Descriptor.Id == "local-acp" && right.SelectedPermissionMode.Mode == AgentPermissionMode.AutoAcceptEdits);

        Assert.Multiple(() =>
        {
            Assert.That(left.SelectedProvider!.Descriptor.Id, Is.EqualTo("codex"));
            Assert.That(left.SelectedPermissionMode.Mode, Is.EqualTo(AgentPermissionMode.Supervised));
            Assert.That(left.SelectedThread!.Model, Is.EqualTo("previous-model"));
            Assert.That(right.SelectedThread, Is.Null);
        });
        const string prompt = "$beutl-agent-look-effect-chain Check the current scene";
        AgentTurnRequest? sent = null;
        bridge.Script = (request, _) =>
        {
            sent = request;
            return Task.CompletedTask;
        };
        right.Prompt = prompt;
        await right.SendAsync();
        Assert.That(bridge.OpenedSession!.Model, Is.EqualTo("new-model"));
        Assert.That(workspace.BundledSkills.Any(skill => skill.Name == "beutl-agent-look-effect-chain"
            && skill.Kind == AgentComposerSuggestionKind.Skill && !string.IsNullOrWhiteSpace(skill.Description)), Is.True);
        Assert.That(sent!.Text, Is.EqualTo(prompt));
        Assert.That(sent.BundledSkills!.Single().Name, Is.EqualTo("beutl-agent-look-effect-chain"));
        Assert.That(sent.BundledSkills!.Single().Instructions, Does.Contain("# Beutl"));

        settings.RuntimeSettings.RemoveProvider("local-acp");
        await HeadlessTestHelpers.WaitUntilAsync(() => left.Providers.All(p => p.Descriptor.Id != "local-acp")
            && right.SelectedProvider is { IsAvailable: false, Descriptor.Id: "local-acp" });
        Assert.That(right.SelectedThread!.ProviderId, Is.EqualTo("local-acp"));
    }

    // Off by default. While the setting is on, the tab offers and resolves the film-craft skill and tells the MCP server it
    // starts to serve the skill's references; a change applies to the next suggestion and the next turn.
    [AvaloniaTest]
    public async Task OffersAndServesTheFilmCraftSkillOnlyWhileItsSettingIsOn()
    {
        var (project, _, editor) = await TestShell.OpenNewSceneAsync("Film Craft", 720, 480, 24,
            duration: MediaTime.FromSeconds(6));
        string home = BeutlHomeIsolation.CurrentHome!;
        var config = new AiAgentConfig
        {
            StdioCommand = { Value = "custom-mcp" },
            CodexExecutablePath = { Value = Environment.ProcessPath! },
        };
        await using var endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor,
            AgentHostTestHelpers.AvailablePort(), "film-craft-token",
            registryDirectory: Path.Combine(home, "film-craft-endpoint"));
        var bridge = new AgentTabTestBridge();
        await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(home));
        var workspace = new BeutlAgentWorkspaceHost(runtime, endpoint, config, home);
        AgentProviderDescriptor provider = workspace.GetProviders().Single(provider => provider.Id == "codex");
        string projectPath = project.Uri!.LocalPath;
        var thread = await runtime.CreateThreadAsync(projectPath, provider, "Film craft", workspace.DefaultPermissionMode);
        var callbacks = new AgentTurnCallbacks(_ => { }, (_, _) => Task.FromResult(AgentPermissionDecision.RejectOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));
        AgentTurnRequest? sent = null;
        bridge.Script = (request, _) =>
        {
            sent = request;
            return Task.CompletedTask;
        };

        async Task<(IReadOnlyList<AgentSkillInstruction> Skills, IReadOnlyDictionary<string, string> Environment)> SendAsync()
        {
            await workspace.RunTurnAsync(editor, projectPath, provider,
                new AgentTurnRequest(thread.Id, Guid.NewGuid(),
                    "$beutl-agent-film-craft $beutl-agent-timeline-from-shotlist Make a launch film"),
                callbacks, CancellationToken.None);
            var server = (StdioMcpServerSpec)bridge.OpenedSession!.McpServers.Single();
            return (sent!.BundledSkills!, server.Env!);
        }

        string[] offeredByDefault = [.. workspace.BundledSkills.Select(skill => skill.Name)];
        var byDefault = await SendAsync();
        config.EnableFilmCraftSkill.Value = true;
        AgentComposerSuggestion? offered = workspace.BundledSkills.SingleOrDefault(skill => skill.Name == "beutl-agent-film-craft");
        var turnedOn = await SendAsync();

        Assert.Multiple(() =>
        {
            Assert.That(offeredByDefault, Does.Contain("beutl-agent-timeline-from-shotlist").And.Not.Contain("beutl-agent-film-craft"));
            Assert.That(byDefault.Skills.Select(skill => skill.Name), Is.EqualTo(new[] { "beutl-agent-timeline-from-shotlist" }));
            Assert.That(byDefault.Environment.ContainsKey(AgentToolkitOptionalGroups.EnvironmentVariable), Is.False);

            Assert.That(offered?.Kind, Is.EqualTo(AgentComposerSuggestionKind.Skill));
            Assert.That(offered?.Description, Does.Contain("HyperFrames"));
            Assert.That(turnedOn.Skills.Select(skill => skill.Name),
                Is.EquivalentTo(new[] { "beutl-agent-film-craft", "beutl-agent-timeline-from-shotlist" }));
            // The instructions name the references, which the server the tab starts serves as skill:// resources.
            Assert.That(turnedOn.Skills.Single(skill => skill.Name == "beutl-agent-film-craft").Instructions,
                Does.Contain("references/story.md").And.Contain("skill://beutl/beutl-agent-film-craft/"));
            Assert.That(turnedOn.Environment[AgentToolkitOptionalGroups.EnvironmentVariable],
                Is.EqualTo(AgentToolkitOptionalGroups.FilmCraft));
        });
    }

    [AvaloniaTest]
    public async Task InjectsEditorContextAndRecordsOnlyTheAttributedLiveMcpEdit()
    {
        var (project, scene, editor) = await TestShell.OpenNewSceneAsync("Agent Context", 720, 480, 24,
            duration: MediaTime.FromSeconds(6));
        string originalSceneName = scene.Name.Value;
        var element = new Element { Name = { Value = "Selected title" }, Length = { Value = MediaTime.FromSeconds(2) } };
        scene.Children.Add(element);
        editor.HistoryManager.Commit("Set up the scene");
        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(1.5));
        editor.GetRequiredService<IEditorSelection>().SelectedElements.Add(element);

        string home = BeutlHomeIsolation.CurrentHome!;
        var config = new AiAgentConfig
        {
            StdioCommand = { Value = "custom-mcp" },
            StdioArguments = { Value = "--option\r\nvalue with spaces" },
            CodexExecutablePath = { Value = Environment.ProcessPath! },
            CustomRuntimeProvidersJson = { Value = """[{"id":"custom","displayName":"Custom","command":"acp","arguments":["serve"]}]""" }
        };
        await using var endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor,
            AgentHostTestHelpers.AvailablePort(), "stage2-test-token",
            registryDirectory: Path.Combine(home, "stage2-endpoint"));
        var bridge = new AgentTabTestBridge();
        await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(home));
        var workspace = new BeutlAgentWorkspaceHost(runtime, endpoint, config, home);
        var providers = workspace.GetProviders();
        Assert.That(providers.Select(provider => provider.Id), Is.EqualTo(new[] { "claude", "codex", "custom" }));
        var provider = providers[1];
        string projectPath = project.Uri!.LocalPath;
        var thread = await runtime.CreateThreadAsync(projectPath, provider, "Live test", workspace.DefaultPermissionMode);
        string framePath = Path.Combine(home, "frame.png");
        var attachments = new[] { new AgentAttachedFile(framePath, "image/png", "frame.png") };
        AgentUserAttachment[] userAttachments = [new(framePath, "frame.png", "image/png", null, true)];
        var callbacks = new AgentTurnCallbacks(_ => { }, (_, _) => Task.FromResult(AgentPermissionDecision.RejectOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));
        AgentContextSnapshot? observedContext = null;

        bridge.Script = async (request, ct) =>
        {
            observedContext = request.Context;
            var mcp = (StdioMcpServerSpec)bridge.OpenedSession!.McpServers.Single();
            await endpoint.StartAsync(ct);
            await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = endpoint.EndpointUri!,
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer " + endpoint.Token,
                    [AgentHostPeerClient.AgentThreadHeader] = mcp.Env![AgentHostPeerClient.AgentThreadEnvironmentVariable]
                }
            }), cancellationToken: ct);
            var result = await client.CallToolAsync("apply_edit", new Dictionary<string, object?>
            {
                ["sceneId"] = scene.Id.Value.ToString("D"),
                ["schemaVersion"] = "1",
                ["patch"] = new JsonObject { ["Name"] = "Edited live" }
            }, cancellationToken: ct);
            AgentHostTestHelpers.Success(result);
        };

        var turn = new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Rename the scene")
        {
            Attachments = userAttachments,
            IncludeSceneContext = true
        };
        await workspace.RunTurnAsync(editor, projectPath, provider, turn, callbacks, CancellationToken.None);
        var server = (StdioMcpServerSpec)bridge.OpenedSession!.McpServers.Single();
        Assert.Multiple(() =>
        {
            Assert.That(endpoint.IsRunning, Is.True);
            Assert.That(server.Name, Is.EqualTo("beutl"));
            Assert.That(server.Command, Is.EqualTo("custom-mcp"));
            Assert.That(server.Args, Is.EqualTo(new[] { "--option", "value with spaces" }));
            Assert.That(server.Env!["BEUTL_HOME"], Is.EqualTo(home));
            Assert.That(server.Env.Values, Does.Not.Contain(endpoint.Token));
            Assert.That(observedContext!.InstanceId, Is.EqualTo(endpoint.InstanceId));
            Assert.That(observedContext.ProjectPath, Is.EqualTo(projectPath));
            Assert.That(observedContext.ProjectName, Is.EqualTo(Path.GetFileNameWithoutExtension(projectPath)));
            Assert.That(observedContext.SceneId, Is.EqualTo(scene.Id.Value.ToString("D")));
            Assert.That(observedContext.SceneName, Is.EqualTo(originalSceneName));
            Assert.That(observedContext.FrameWidth, Is.EqualTo(720));
            Assert.That(observedContext.FrameHeight, Is.EqualTo(480));
            Assert.That(observedContext.FrameRate, Is.EqualTo(24));
            Assert.That(observedContext.DurationSeconds, Is.EqualTo(6));
            Assert.That(observedContext.PlayheadSeconds, Is.EqualTo(1.5));
            Assert.That(observedContext.SelectedElementIds, Is.EqualTo(new[] { element.Id.Value.ToString("D") }));
            Assert.That(observedContext.AttachedFiles, Is.EqualTo(attachments));
            Assert.That(scene.Name.Value, Is.EqualTo("Edited live"));
        });

        var entries = await runtime.LoadTimelineAsync(projectPath, thread.Id);
        Assert.That(entries.OfType<AgentTurnHistoryRecorded>().Single().TransactionCount, Is.EqualTo(1));
        Assert.That(workspace.CanRevertTurn(editor, turn.TurnId), Is.True);
        Assert.That((await workspace.RevertTurnAsync(editor, turn.TurnId, CancellationToken.None)).Result, Is.EqualTo(AgentTurnRevertResult.Reverted));
        Assert.That(scene.Name.Value, Is.EqualTo(originalSceneName));

        bridge.Script = (request, _) =>
        {
            observedContext = request.Context;
            return Task.CompletedTask;
        };
        Assert.That(runtime.PredictsNextMessages, Is.False);
        config.SuggestNextMessage.Value = true;
        await workspace.RunTurnAsync(editor, projectPath, provider, turn with { TurnId = Guid.NewGuid(), IncludeSceneContext = false },
            callbacks, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(runtime.PredictsNextMessages, Is.True);
            Assert.That(observedContext!.SceneId, Is.Null);
            Assert.That(observedContext.PlayheadSeconds, Is.Null);
            Assert.That(observedContext.SelectedElementIds, Is.Empty);
            Assert.That(observedContext.AttachedFiles, Is.EqualTo(attachments));
        });
    }

    [AvaloniaTest]
    public async Task ATurnRecordsEverySceneItEditsAndRevertsWhatEachSceneAllows()
    {
        await TestReset.ResetShellAsync();
        string home = BeutlHomeIsolation.CurrentHome!;
        string directory = Path.Combine(home, "turn-scenes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        Project project = (await TestShell.Project.CreateProject(640, 360, new Rational(30), 44100, "Opening", directory))!;
        Scene opening = project.Items.OfType<Scene>().Single();
        opening.Name.Value = "Opening";
        Scene endCard = ProjectOperations.AddScene(project, new SceneCreateOptions(
            640, 360, TimeSpan.Zero, TimeSpan.FromSeconds(5), "End card"));
        ProjectOperations.Save(project);
        TestShell.Editor.ActivateTabItem(opening);
        HeadlessTestHelpers.Settle();
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;

        await using var endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor,
            AgentHostTestHelpers.AvailablePort(), "turn-scenes-token",
            registryDirectory: Path.Combine(home, "turn-scenes-endpoint"));
        var bridge = new AgentTabTestBridge();
        await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(home));
        var workspace = new BeutlAgentWorkspaceHost(runtime, endpoint,
            new AiAgentConfig { CodexExecutablePath = { Value = Environment.ProcessPath! } }, home);
        var provider = workspace.GetProviders().Single(item => item.Id == "codex");
        string projectPath = project.Uri!.LocalPath;
        var thread = await runtime.CreateThreadAsync(projectPath, provider, "Two scenes", workspace.DefaultPermissionMode);
        var callbacks = new AgentTurnCallbacks(_ => { }, (_, _) => Task.FromResult(AgentPermissionDecision.RejectOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));
        bridge.Script = (_, ct) => RenameAsync(endpoint, bridge, ct,
            (opening, opening.Name.Value + " (agent)"), (endCard, endCard.Name.Value + " (agent)"));

        var first = new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Rename both scenes");
        await workspace.RunTurnAsync(editor, projectPath, provider, first, callbacks, CancellationToken.None);
        var recorded = (await runtime.LoadTimelineAsync(projectPath, thread.Id)).OfType<AgentTurnHistoryRecorded>().Single();
        Assert.That(recorded.TransactionCount, Is.EqualTo(2));
        Assert.That(recorded.Scenes!.Select(edits => (edits.Scene, edits.TransactionCount)),
            Is.EqualTo(new[] { ("Opening", 1), ("End card", 1) }));
        Assert.That(workspace.CanRevertTurn(editor, first.TurnId), Is.True);
        var reverted = await workspace.RevertTurnAsync(editor, first.TurnId, CancellationToken.None);
        Assert.That(reverted.Result, Is.EqualTo(AgentTurnRevertResult.Reverted));
        Assert.That(reverted.UnrevertedScenes, Is.Empty);
        Assert.That((opening.Name.Value, endCard.Name.Value), Is.EqualTo(("Opening", "End card")));

        var second = first with { TurnId = Guid.NewGuid() };
        await workspace.RunTurnAsync(editor, projectPath, provider, second, callbacks, CancellationToken.None);
        Assert.That(TestShell.Editor.TryGetTabItem(endCard, out var endCardTab), Is.True);
        var endCardHistory = ((EditViewModel)endCardTab!.Context.Value).HistoryManager;
        endCard.Name.Value = "End card (user)";
        endCardHistory.Commit("Rename the end card");
        var partly = await workspace.RevertTurnAsync(editor, second.TurnId, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(partly.Result, Is.EqualTo(AgentTurnRevertResult.PartlyReverted));
            Assert.That(partly.UnrevertedScenes, Is.EqualTo(new[] { "End card" }));
            Assert.That(opening.Name.Value, Is.EqualTo("Opening"));
            Assert.That(endCard.Name.Value, Is.EqualTo("End card (user)"));
            Assert.That(workspace.CanRevertTurn(editor, second.TurnId), Is.False);
        });

        int changes = 0;
        workspace.TurnHistoryChanged += (_, _) => changes++;
        endCardHistory.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(changes, Is.Positive);
            Assert.That(workspace.CanRevertTurn(editor, second.TurnId), Is.True);
        });
        var rest = await workspace.RevertTurnAsync(editor, second.TurnId, CancellationToken.None);
        Assert.That(rest.Result, Is.EqualTo(AgentTurnRevertResult.Reverted));
        Assert.That(endCard.Name.Value, Is.EqualTo("End card"));
    }

    [AvaloniaTest]
    public async Task GoingBackBeforeTurnsUndoesAllTheirEditsOrSaysWhyItCannotAndTheAgentHearsNothingOfIt()
    {
        await TestReset.ResetShellAsync();
        string home = BeutlHomeIsolation.CurrentHome!;
        string directory = Path.Combine(home, "go-back-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        Project project = (await TestShell.Project.CreateProject(640, 360, new Rational(30), 44100, "Opening", directory))!;
        Scene opening = project.Items.OfType<Scene>().Single();
        opening.Name.Value = "Opening";
        Scene endCard = ProjectOperations.AddScene(project, new SceneCreateOptions(
            640, 360, TimeSpan.Zero, TimeSpan.FromSeconds(5), "End card"));
        ProjectOperations.Save(project);
        TestShell.Editor.ActivateTabItem(opening);
        HeadlessTestHelpers.Settle();
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;

        await using var endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor,
            AgentHostTestHelpers.AvailablePort(), "go-back-token", registryDirectory: Path.Combine(home, "go-back-endpoint"));
        var bridge = new AgentTabTestBridge();
        await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(home));
        var workspace = new BeutlAgentWorkspaceHost(runtime, endpoint,
            new AiAgentConfig { CodexExecutablePath = { Value = Environment.ProcessPath! } }, home);
        var provider = workspace.GetProviders().Single(item => item.Id == "codex");
        string projectPath = project.Uri!.LocalPath;
        var thread = await runtime.CreateThreadAsync(projectPath, provider, "Names", workspace.DefaultPermissionMode);
        var callbacks = new AgentTurnCallbacks(_ => { }, (_, _) => Task.FromResult(AgentPermissionDecision.RejectOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));
        AgentContextSnapshot? context = null;
        async Task RunAsync(params (Scene, string)[] names)
        {
            bridge.Script = (request, ct) =>
            {
                context = request.Context;
                return names.Length > 0 ? RenameAsync(endpoint, bridge, ct, names) : Task.CompletedTask;
            };
            await workspace.RunTurnAsync(editor, projectPath, provider,
                new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Rename") { IncludeSceneContext = true }, callbacks, CancellationToken.None);
        }
        await RunAsync((opening, "Opening 1"));
        await RunAsync((opening, "Opening 2"), (endCard, "End card 2"));
        await RunAsync((opening, "Opening 3"));
        var turns = (await runtime.LoadTimelineAsync(projectPath, thread.Id)).OfType<AgentTurnHistoryRecorded>().Skip(1).ToArray();
        var ids = turns.Select(turn => turn.TurnId!.Value).ToHashSet();

        var edits = workspace.FindTurnEdits(editor, turns)!;
        Assert.Multiple(() =>
        {
            Assert.That((edits.TurnCount, edits.TransactionCount, edits.Obstacle), Is.EqualTo((2, 3, (string?)null)));
            Assert.That(edits.Changes, Has.Count.EqualTo(3).And.Some.Contains("End card 2").And.Some.Contains("Opening 3"));
        });

        TestShell.Editor.TryGetTabItem(endCard, out var endCardTab);
        var endCardHistory = ((EditViewModel)endCardTab!.Context.Value).HistoryManager;
        endCard.Name.Value = "End card (user)";
        endCardHistory.Commit("Rename the end card");
        Assert.That(workspace.FindTurnEdits(editor, turns)!.Obstacle, Is.EqualTo(AgentStrings.SceneEditedSinceTurn));
        Assert.That((await workspace.RevertTurnsAsync(editor, ids, CancellationToken.None)).Result, Is.EqualTo(AgentTurnRevertResult.HistoryChanged));
        Assert.That(opening.Name.Value, Is.EqualTo("Opening 3"), "The other scene stays as it is then.");
        endCardHistory.Undo();

        // What the user has undone by hand is no longer there to undo: the whole third turn, and all that was done to the end card.
        editor.HistoryManager.Undo();
        endCardHistory.Undo();
        edits = workspace.FindTurnEdits(editor, turns)!;
        Assert.That((edits.TurnCount, edits.TransactionCount, edits.Obstacle), Is.EqualTo((1, 1, (string?)null)));
        var reverted = await workspace.RevertTurnsAsync(editor, ids, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(reverted.Result, Is.EqualTo(AgentTurnRevertResult.Reverted));
            Assert.That((opening.Name.Value, endCard.Name.Value), Is.EqualTo(("Opening 1", "End card")));
            Assert.That(workspace.FindTurnEdits(editor, turns), Is.Null);
        });

        // A turn that left the conversation takes what became of its edits with it.
        await RunAsync();
        Assert.That(context!.UndoneSelfEditsCount, Is.EqualTo(2));
        foreach (Guid id in ids)
            workspace.ForgetTurn(id);
        await RunAsync();
        Assert.That(context!.UndoneSelfEditsCount, Is.Null);

        var earlier = new AgentTurnHistoryRecorded(thread.Id, Guid.NewGuid(), DateTimeOffset.UtcNow, 3, ["Move title", "Agent edit", "Agent edit"],
            [new("Opening", 3)]);
        edits = workspace.FindTurnEdits(editor, [earlier])!;
        Assert.Multiple(() =>
        {
            Assert.That((edits.TransactionCount, edits.Obstacle), Is.EqualTo((3, AgentStrings.TurnEditsNotInHistory)), "Beutl has restarted since.");
            Assert.That(edits.Changes, Is.EqualTo(new[] { "3 edits of 'Opening': Move title, Agent edit" }));
        });

        // One of the two scenes of the turn has closed, so its record stands for both.
        await RunAsync((opening, "Opening 4"), (endCard, "End card 4"));
        var last = (await runtime.LoadTimelineAsync(projectPath, thread.Id)).OfType<AgentTurnHistoryRecorded>().Last();
        Assert.That(workspace.FindTurnEdits(editor, [last]), Has.Property("TransactionCount").EqualTo(2).And.Property("Obstacle").Null);
        await TestShell.Editor.CloseTabItem(endCard);
        HeadlessTestHelpers.Settle();
        edits = workspace.FindTurnEdits(editor, [last])!;
        Assert.That((edits.TurnCount, edits.TransactionCount, edits.Changes.Count, edits.Obstacle),
            Is.EqualTo((1, 2, 1, AgentStrings.TurnEditsNotInHistory)));
        Assert.That((await workspace.RevertTurnsAsync(editor, new HashSet<Guid> { last.TurnId!.Value }, CancellationToken.None)).Result,
            Is.EqualTo(AgentTurnRevertResult.Unavailable));
        Assert.That(opening.Name.Value, Is.EqualTo("Opening 4"));
    }

    private const string Film = """
        <div data-composition-id="main" data-start="0" data-duration="10" data-width="640" data-height="360">
          <section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">Intro</section>
          <section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>
        </div>
        """;

    // An agent changes an HTML composition in its file. Undoing its turn takes that back too, also where nothing else was edited or where clips came
    // and went after an edit with Beutl's tools. A file that somebody has written since keeps its text, and both sides hear of it (#6525).
    [TestCase(false, false, false)]
    [TestCase(true, false, false)]
    [TestCase(true, true, false)]
    [TestCase(true, false, true)]
    [TestCase(false, true, true)]
    [AvaloniaTest]
    public async Task UndoingATurnPutsBackTheHtmlItWroteUnlessItWasWrittenSince(bool editsScene, bool changesClips, bool isWrittenSince)
    {
        await using FilmInAgentTab film = await FilmInAgentTab.OpenAsync();
        (EditViewModel editor, Scene scene, string file) = (film.Editor, film.Scene, film.File);
        (AgentHostEndpoint endpoint, AgentTabTestBridge bridge) = (film.Endpoint, film.Bridge);
        BeutlAgentWorkspaceHost workspace = film.Workspace;
        string changed = Film.Replace(">Intro<", " style=\"color: red\">Welcome<");
        if (changesClips)
        {
            changed = changed.Replace("data-start=\"1\" data-duration=\"4\" data-track-index=\"2\">Title<", "data-start=\"2\" data-duration=\"4\" data-track-index=\"2\">Title<")
                .Replace("  <section id=\"intro\"", "  <section id=\"extra\" class=\"clip\" data-start=\"7\" data-duration=\"2\" data-track-index=\"3\">Extra</section>\n  <section id=\"intro\"");
        }
        bridge.Script = async (_, ct) =>
        {
            if (editsScene) await RenameAsync(endpoint, bridge, ct, (scene, "Agent"));
            await File.WriteAllTextAsync(file, changed, ct);
        };
        (string, MediaTime, int)[] before = Elements();
        string name = scene.Name.Value;

        Guid turnId = await film.RunTurnAsync();

        var turn = (await film.Runtime.LoadTimelineAsync(film.ProjectPath, film.ThreadId)).OfType<AgentTurnHistoryRecorded>().Single();
        (string, MediaTime, int)[] after = Elements();
        Assert.Multiple(() =>
        {
            Assert.That(workspace.FindTurnEdits(editor, [turn]), Has.Property("TransactionCount").EqualTo(editsScene ? 2 : 1).And.Property("Obstacle").Null);
            Assert.That(after.Any(item => item.Item1 == "extra"), Is.EqualTo(changesClips));
        });
        string since = changed.Replace("Welcome", "Hi");
        if (isWrittenSince) File.WriteAllText(file, since);

        var reverted = await workspace.RevertTurnsAsync(editor, new HashSet<Guid> { turnId }, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(reverted.Result, Is.EqualTo(AgentTurnRevertResult.Reverted));
            Assert.That(reverted.KeptFiles, Is.EqualTo(isWrittenSince ? new[] { file } : []));
            Assert.That(scene.Name.Value, Is.EqualTo(name));
            Assert.That(Elements(), Is.EqualTo(before));
            if (isWrittenSince) Assert.That(File.ReadAllText(file), Does.Contain(">Hi<"));
            else Assert.That(File.ReadAllText(file), Is.EqualTo(Film));
        });
        if (isWrittenSince) return;

        int steps = editor.HistoryManager.RedoCount;
        for (int i = 0; i < steps; i++) editor.HistoryManager.Redo();
        Assert.Multiple(() =>
        {
            Assert.That(Elements(), Is.EqualTo(after));
            Assert.That(File.ReadAllText(file), Is.EqualTo(changed));
        });
        for (int i = 0; i < steps; i++) editor.HistoryManager.Undo();

        // What the agent writes again is as new to the scene as it was the first time.
        Assert.That(File.ReadAllText(file), Is.EqualTo(Film));
        File.WriteAllText(file, changed);
        editor.HtmlCompositions!.ReadChanged();
        Assert.That(Elements(), Is.EqualTo(after));

        (string, MediaTime, int)[] Elements()
            => [.. scene.Children.Select(element => (element.Name.Value, element.Start.Value, element.ZIndex.Value)).Order()];
    }

    // The picture from before a turn shows the page that the turn has changed in its file as it was then, and the one from after it as the turn left
    // it, also where the file was written since (#6846).
    [TestCase(false)]
    [TestCase(true)]
    [AvaloniaTest]
    public async Task ThePicturesOfATurnShowTheHtmlBeforeAndAfterIt(bool isWrittenSince)
    {
        IHtmlPageProvider? previous = TestShell.Decoders.HtmlPages;
        TestShell.Decoders.HtmlPages = new ColorBrowser();
        try
        {
            await using FilmInAgentTab film = await FilmInAgentTab.OpenAsync();
            film.Bridge.Script = (_, ct) => File.WriteAllTextAsync(film.File, Film.Replace(">Intro<", ">Red<"), ct);
            Guid turnId = await film.RunTurnAsync();
            if (isWrittenSince)
            {
                File.WriteAllText(film.File, Film.Replace(">Intro<", ">Lime<"));
                film.Editor.HtmlCompositions!.ReadChanged();
            }

            AgentTurnFrames? frames = await film.Workspace.RenderTurnAsync(film.Editor, turnId, CancellationToken.None);

            Assert.That(frames, Is.Not.Null);
            Assert.That((ColorOf(frames!.Before), ColorOf(frames.After)), Is.EqualTo(("blue", "red")));
        }
        finally
        {
            TestShell.Decoders.HtmlPages = previous;
        }

        static string ColorOf(byte[] picture)
        {
            using var bitmap = SKBitmap.Decode(picture);
            SKColor color = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
            return color is { Red: > 200, Green: < 50, Blue: < 50 } ? "red" : color is { Red: < 50, Green: < 50, Blue: > 200 } ? "blue" : color.ToString();
        }
    }

    // Fills a page with the color that its text names, and with blue where it names none.
    private sealed class ColorBrowser : IHtmlPageProvider
    {
        public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken) => new Page(request);

        private sealed class Page(HtmlPageRequest request) : IHtmlPage
        {
            private readonly string _text = request.EntryText ?? File.ReadAllText(Path.Combine(request.Folder, request.EntryFile));

            public bool HasFrameContract => false;

            public double? Duration => null;

            public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken)
            {
                var frame = new Bitmap(
                    (int)(request.Width * request.DeviceScaleFactor), (int)(request.Height * request.DeviceScaleFactor),
                    BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);
                // Little-endian, so alpha, red, green and blue.
                MemoryMarshal.Cast<byte, uint>(frame.GetPixelSpan()).Fill(_text.Contains(">Red<") ? 0xFFFF0000 : _text.Contains(">Lime<") ? 0xFF00FF00 : 0xFF0000FF);
                return frame;
            }

            public void Dispose()
            {
            }
        }
    }

    // A scene with the composition Film, and a thread of the Agent tab whose agent does what Bridge.Script says.
    private sealed class FilmInAgentTab : IAsyncDisposable
    {
        private AgentProviderDescriptor _provider = null!;

        public EditViewModel Editor { get; private init; } = null!;

        public Scene Scene { get; private init; } = null!;

        public string File { get; private init; } = null!;

        public string ProjectPath { get; private init; } = null!;

        public AgentHostEndpoint Endpoint { get; private init; } = null!;

        public AgentTabTestBridge Bridge { get; } = new();

        public AgentRuntimeManager Runtime { get; private set; } = null!;

        public BeutlAgentWorkspaceHost Workspace { get; private set; } = null!;

        public Guid ThreadId { get; private set; }

        public static async Task<FilmInAgentTab> OpenAsync()
        {
            await TestReset.ResetShellAsync();
            string home = BeutlHomeIsolation.CurrentHome!;
            string directory = Path.Combine(home, "html-turn-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            Project project = (await TestShell.Project.CreateProject(640, 360, new Rational(30), 44100, "Film", directory))!;
            Scene scene = project.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            HeadlessTestHelpers.Settle();
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            string file = Path.Combine(directory, "film.html");
            System.IO.File.WriteAllText(file, Film);
            await editor.GetRequiredService<SceneFileImporter>().AddAsync(scene, [file], MediaTime.Zero, 0);
            HeadlessTestHelpers.Settle();
            editor.HtmlCompositions!.ReconcileAll();
            editor.HistoryManager.Commit("Add the film");

            var film = new FilmInAgentTab
            {
                Editor = editor,
                Scene = scene,
                File = file,
                ProjectPath = project.Uri!.LocalPath,
                Endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor,
                    AgentHostTestHelpers.AvailablePort(), "html-turn-token", registryDirectory: Path.Combine(home, "html-turn-endpoint")),
            };
            TestShell.Editor.AgentHost = film.Endpoint;
            film.Runtime = new AgentRuntimeManager(film.Bridge, new AgentThreadStore(home));
            film.Workspace = new BeutlAgentWorkspaceHost(film.Runtime, film.Endpoint,
                new AiAgentConfig { CodexExecutablePath = { Value = Environment.ProcessPath! } }, home);
            film._provider = film.Workspace.GetProviders().Single(item => item.Id == "codex");
            film.ThreadId = (await film.Runtime.CreateThreadAsync(film.ProjectPath, film._provider, "Film", film.Workspace.DefaultPermissionMode)).Id;
            return film;
        }

        public async Task<Guid> RunTurnAsync()
        {
            var request = new AgentTurnRequest(ThreadId, Guid.NewGuid(), "Change the film") { IncludeSceneContext = true };
            await Workspace.RunTurnAsync(Editor, ProjectPath, _provider, request,
                new AgentTurnCallbacks(_ => { }, (_, _) => Task.FromResult(AgentPermissionDecision.RejectOnce),
                    (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>())),
                CancellationToken.None);
            return request.TurnId;
        }

        public async ValueTask DisposeAsync()
        {
            TestShell.Editor.AgentHost = null;
            await Runtime.DisposeAsync();
            await Endpoint.DisposeAsync();
        }
    }

    // Renames scenes as an agent does, through the live MCP server.
    private static async Task RenameAsync(
        AgentHostEndpoint endpoint, AgentTabTestBridge bridge, CancellationToken cancellationToken, params (Scene Scene, string Name)[] names)
    {
        var mcp = (StdioMcpServerSpec)bridge.OpenedSession!.McpServers.Single();
        await endpoint.StartAsync(cancellationToken);
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = endpoint.EndpointUri!,
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer " + endpoint.Token,
                [AgentHostPeerClient.AgentThreadHeader] = mcp.Env![AgentHostPeerClient.AgentThreadEnvironmentVariable]
            }
        }), cancellationToken: cancellationToken);
        foreach (var (scene, name) in names)
        {
            AgentHostTestHelpers.Success(await client.CallToolAsync("apply_edit", new Dictionary<string, object?>
            {
                ["sceneId"] = scene.Id.Value.ToString("D"),
                ["schemaVersion"] = "1",
                ["patch"] = new JsonObject { ["Name"] = name }
            }, cancellationToken: cancellationToken));
        }
    }
}
