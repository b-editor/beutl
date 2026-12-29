using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Agents;
using Microsoft.Extensions.Logging;

namespace Beutl.Agents.Tests;

public sealed class WorkerAgentRuntimeBridgeTests
{
    private DirectoryInfo _directory = null!;
    private CancellationTokenSource _timeout = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("beutl-agents-tests-");
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    }

    [TearDown]
    public void TearDown()
    {
        _timeout.Dispose();
        _directory.Delete(recursive: true);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void LocatesWorkerInPublishedAndDevelopmentLayouts(bool nested)
    {
        const string name = "Beutl.Agents.Worker";
        string workerDirectory = nested ? _directory.CreateSubdirectory(name).FullName : _directory.FullName;
        string executable = Path.Combine(workerDirectory, OperatingSystem.IsWindows() ? name + ".exe" : name);
        File.WriteAllText(executable, "");

        var info = WorkerAgentRuntimeBridge.CreateStartInfo(_directory.FullName);

        Assert.Multiple(() =>
        {
            Assert.That(info.FileName, Is.EqualTo(executable));
            Assert.That(info.WorkingDirectory, Is.EqualTo(workerDirectory));
        });
    }

    [Test]
    public async Task PingLoadsEmbeddedNodeAndDisposalExitsWorker()
    {
        var diagnostics = new WorkerDiagnostics();
        await using var bridge = new WorkerAgentRuntimeBridge(logger: diagnostics);

        var health = await bridge.PingAsync(_timeout.Token);
        using var process = Process.GetProcessById(health.ProcessId);
        Assert.That(Version.Parse(health.NodeVersion).Major, Is.EqualTo(26));
        string executableName = Path.GetFileName(health.NodeExecutablePath);
        if (OperatingSystem.IsWindows() && executableName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            executableName = executableName[..^4];
        Assert.That(executableName, Is.AnyOf("Beutl.Agents.Worker", "dotnet"));
        Assert.That((await bridge.PingAsync(_timeout.Token)).ProcessId, Is.EqualTo(health.ProcessId));

        await bridge.DisposeAsync();
        Assert.That(process.HasExited, Is.True);
        Assert.That(diagnostics.Lines, Does.Contain("Agent worker exited with code 0."));
    }

    [Test]
    public async Task AcpStreamsThroughSdkAndRoundsTripsPermissionsCancelAndLoad()
    {
        var diagnostics = new WorkerDiagnostics();
        await using var bridge = new WorkerAgentRuntimeBridge(logger: diagnostics);
        var timeline = Capture(bridge);
        var requests = new ConcurrentQueue<AgentPermissionRequest>();
        bridge.PermissionHandler = async (request, _) =>
        {
            await Task.Yield();
            requests.Enqueue(request);
            return AgentPermissionDecision.AllowOnce;
        };
        var session = Session(AgentProviderKind.Acp, "acp") with
        {
            PermissionModes = new Dictionary<AgentPermissionMode, string> { [AgentPermissionMode.Supervised] = "ask" }
        };
        var opened = await bridge.OpenSessionAsync(session, _timeout.Token);
        Assert.That(opened.ExternalSessionId, Is.EqualTo("acp-saved-session"));

        var result = await bridge.RunTurnAsync(Turn(session, "exercise"), _timeout.Token);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed));
            Assert.That(timeline.OfType<AgentAssistantTextDelta>().Select(item => item.Text), Is.EqualTo(new[] { "hello ", "from ACP" }));
            Assert.That(timeline.OfType<AgentAssistantMessageCompleted>().Single().Text, Is.EqualTo("hello from ACP"));
            Assert.That(timeline.OfType<AgentReasoningDelta>().Single().Text, Is.EqualTo("thinking"));
            Assert.That(timeline.OfType<AgentPlanUpdated>().Single(p => p.PlanId is null).Steps.Single().Status, Is.EqualTo(AgentPlanStepStatus.InProgress));
            var plans = timeline.OfType<AgentPlanUpdated>().Where(p => p.PlanId != null).ToArray();
            Assert.That(plans.Select(p => p.PlanId), Is.EqualTo(new[] { "a", "b", "a", "b" }));
            Assert.That(plans.Select(p => p.Markdown), Is.EqualTo(new string?[] { null, "**Review** b", "**Review** a", null }));
            Assert.That(plans.Select(p => p.Steps.SingleOrDefault()?.Text), Is.EqualTo(new string?[] { "Edit a", null, null, "Edit b" }));
            Assert.That(plans.SelectMany(p => p.Steps).All(s => s.Status == AgentPlanStepStatus.Completed), Is.True);
            Assert.That(JsonSerializer.Serialize(plans), Does.Not.Contain("private-plan.md"));
            Assert.That(timeline.OfType<AgentPlanRemoved>().Select(p => p.PlanId), Is.EqualTo(new[] { "a", "unknown" }));
            Assert.That(timeline.OfType<AgentToolCallStarted>().Single().McpServerName, Is.EqualTo("beutl"));
            Assert.That(timeline.OfType<AgentToolCallCompleted>().Single().Outputs!.Single().MimeType, Is.EqualTo("image/png"));
            Assert.That(requests.Single().McpServerName, Is.EqualTo("beutl"));
            Assert.That(timeline.OfType<AgentPermissionResolved>().Single().Decision, Is.EqualTo(AgentPermissionDecision.AllowOnce));
        });

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token);
        var waiting = WaitForDelta(bridge, "waiting");
        var waitTurn = Turn(session, "wait");
        var running = bridge.RunTurnAsync(waitTurn, cancel.Token);
        await waiting.WaitAsync(_timeout.Token);
        Assert.That(await bridge.SteerTurnAsync(waitTurn with { Text = "Try to steer" }, _timeout.Token), Is.False);
        await cancel.CancelAsync();
        await Assert.ThatAsync(async () => await running, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(timeline.OfType<AgentTurnCancelled>().Count(), Is.EqualTo(1));

        await bridge.OpenSessionAsync(session with { ExternalSessionId = opened.ExternalSessionId }, _timeout.Token);
        Assert.That(timeline.OfType<AgentAssistantTextDelta>().Any(item => item.Text == "replayed history"), Is.False);
        await bridge.CloseSessionAsync(session.ThreadId, _timeout.Token);
        await bridge.DisposeAsync();
        Assert.That(ReadMockLog(), Does.Contain("session/new").And.Contain("session/set_mode").And.Contain("session/cancel").And.Contain("session/load"));
        Assert.That(diagnostics.Lines, Does.Contain("Agent worker: mock ACP initialized"));
    }

    [Test]
    public async Task AcpWithoutLoadSessionHandsOffConversationWhenReopened()
    {
        var store = new AgentThreadStore(_directory.FullName);
        var bridge = new WorkerAgentRuntimeBridge();
        await using var runtime = new AgentRuntimeManager(bridge, store);
        var session = Session(AgentProviderKind.Acp, "acp");
        var environment = new Dictionary<string, string>(session.Environment!)
        {
            ["BEUTL_MOCK_ACP_NO_LOAD"] = "1"
        };
        var provider = new AgentProviderDescriptor("acp-no-load", AgentProviderKind.Acp, "Mock ACP",
            session.ExecutablePath, session.Arguments, environment);
        string project = Path.Combine(_directory.FullName, "project.beutl");
        var ct = _timeout.Token;

        var thread = await runtime.CreateThreadAsync(project, provider, "Non-resumable ACP", cancellationToken: ct);
        await RunTurnAsync(runtime, project, thread.Id, provider, "acp handoff turn 1", session.McpServers, ct);
        Assert.That((await store.GetAsync(project, thread.Id, ct))!.ExternalSessionId, Is.Null);

        await RunTurnAsync(runtime, project, thread.Id, provider, "acp handoff turn 2", session.McpServers, ct);
        await bridge.CloseSessionAsync(thread.Id, ct);
        await RunTurnAsync(runtime, project, thread.Id, provider, "acp handoff turn 3", session.McpServers, ct);
        await RunTurnAsync(runtime, project, thread.Id, provider, "acp handoff turn 4", session.McpServers, ct);

        var prompts = ReadMockLog().Where(line => line.StartsWith("acp-handoff=", StringComparison.Ordinal)).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(prompts, Has.Length.EqualTo(4));
            Assert.That(prompts[0], Does.Not.Contain("acp handoff reply"));
            Assert.That(prompts[1], Does.Not.Contain("acp handoff turn 1"));
            Assert.That(prompts[2], Does.Contain("acp handoff turn 1").And.Contain("acp handoff turn 2").And.Contain("acp handoff reply"));
            Assert.That(prompts[3], Does.Not.Contain("acp handoff turn 1"));
            Assert.That(ReadMockLog(), Does.Not.Contain("session/load"));
        });
    }

    [Test]
    public async Task CancellingAcpTurnAlsoCancelsPendingHostPermission()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.PermissionHandler = async (_, token) =>
        {
            requested.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return AgentPermissionDecision.AllowOnce;
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
        };

        var session = Session(AgentProviderKind.Acp, "acp");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var turn = Turn(session, "permission pending");
        var running = bridge.RunTurnAsync(turn, _timeout.Token);
        await requested.Task.WaitAsync(_timeout.Token);
        await bridge.CancelTurnAsync(turn.ThreadId, turn.TurnId, _timeout.Token);
        await cancelled.Task.WaitAsync(_timeout.Token);
        Assert.That((await running).Status, Is.EqualTo(AgentTurnStatus.Cancelled));
        Assert.That(ReadMockLog(), Does.Contain("session/cancel"));
    }

    [TestCase(AgentPermissionMode.Supervised)]
    [TestCase(AgentPermissionMode.Auto)]
    public async Task CodexUsesAppServerForApprovalQuestionsInterruptAndResume(AgentPermissionMode mode)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        bridge.PermissionHandler = (request, _) => Task.FromResult(request.Description == "sample"
            ? AgentPermissionDecision.AllowAlways : AgentPermissionDecision.RejectOnce);
        bridge.QuestionHandler = (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(
            new Dictionary<string, string[]> { ["choice"] = ["A"], ["secret"] = ["mock-code"] });

        var session = Session(AgentProviderKind.Codex, "codex") with { PermissionMode = mode, ReasoningEffort = "max" };
        var info = await bridge.OpenSessionAsync(session, _timeout.Token);
        var result = await bridge.RunTurnAsync(Turn(session, "exercise"), _timeout.Token);
        Assert.Multiple(() =>
        {
            Assert.That(info.ExternalSessionId, Is.EqualTo("codex-saved-session"));
            Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed));
            Assert.That(timeline.OfType<AgentAssistantTextDelta>().Single().Text, Is.EqualTo("hello from Codex"));
            Assert.That(timeline.OfType<AgentToolCallUpdated>().Single().Message, Is.EqualTo("out"));
            Assert.That(timeline.OfType<AgentPermissionResolved>().Single().Decision, Is.EqualTo(AgentPermissionDecision.AllowAlways));
            var questions = timeline.OfType<AgentUserQuestionRequested>().Single().Request.Questions;
            Assert.That(questions[0].Text, Is.EqualTo("Choose a value"));
            Assert.That(questions[0].Header, Is.EqualTo("Value"));
            Assert.That(questions[0].IsOther, Is.False);
            Assert.That(questions[0].Options, Is.EqualTo(new AgentQuestionOption[] { new("A", "First"), new("B", "Second") }));
            Assert.That(questions[1].Header, Is.EqualTo("Access"));
            Assert.That(questions[1].IsSecret, Is.True);
            Assert.That(questions[1].IsOther, Is.True);
            Assert.That(questions[1].Options, Is.Null);
            Assert.That(timeline.OfType<AgentUserQuestionResolved>().Single().Answered, Is.True);
        });

        var waiting = WaitForDelta(bridge, "waiting");
        var turn = Turn(session, "wait");
        var running = bridge.RunTurnAsync(turn, _timeout.Token);
        await waiting.WaitAsync(_timeout.Token);
        await bridge.CancelTurnAsync(turn.ThreadId, turn.TurnId, _timeout.Token);
        Assert.That((await running).Status, Is.EqualTo(AgentTurnStatus.Cancelled));
        await bridge.OpenSessionAsync(session with { ExternalSessionId = info.ExternalSessionId }, _timeout.Token);
        await bridge.CloseSessionAsync(session.ThreadId, _timeout.Token);
        Assert.That(ReadMockLog(), Does.Contain("codex initialize").And.Contain("thread/start").And.Contain("turn/interrupt")
            .And.Contain("thread/resume").And.Contain("codex effort=max"));
    }

    [TestCase("chatgpt", null, "auto")]
    [TestCase("chatgpt", "none", "none")]
    [TestCase("apiKey", "detailed", "detailed")]
    // It may be refused a summary, which would end every turn.
    [TestCase("apiKey", null, null)]
    [TestCase("unsupported", null, null)]
    public async Task CodexIsAskedWhatItThinksAboutAndTellsItPartByPart(string account, string? configured, string? asked)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var session = Session(AgentProviderKind.Codex, "codex");
        var environment = new Dictionary<string, string>(session.Environment!) { ["BEUTL_MOCK_CODEX_ACCOUNT"] = account };
        if (configured is not null)
            environment["BEUTL_MOCK_CODEX_SUMMARY"] = configured;
        session = session with { Environment = environment };
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var result = await bridge.RunTurnAsync(Turn(session, "think aloud"), _timeout.Token);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
            Assert.That(ReadMockLog(), Does.Contain("codex summary=" + (asked ?? "not asked for")));
            Assert.That(string.Concat(timeline.OfType<AgentReasoningDelta>().Select(delta => delta.Text)), Is.EqualTo(
                "**Looking at the scene**\n\n**Choosing fonts**\n\n**Planning the edit**\n\n**Checking a frame**\n\n**Writing the reply**\n\n"));
        });
    }

    [Test]
    public async Task CodexIsNotAskedAgainOnceItIsRefusedASummary()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var session = Session(AgentProviderKind.Codex, "codex");
        session = session with
        {
            Environment = new Dictionary<string, string>(session.Environment!)
            {
                ["BEUTL_MOCK_CODEX_ACCOUNT"] = "chatgpt",
                ["BEUTL_MOCK_CODEX_REFUSES_SUMMARY"] = "1"
            }
        };
        await bridge.OpenSessionAsync(session, _timeout.Token);
        Assert.That((await bridge.RunTurnAsync(Turn(session, "think aloud"), _timeout.Token)).Status, Is.EqualTo(AgentTurnStatus.Failed));
        Assert.That((await bridge.RunTurnAsync(Turn(session, "think aloud"), _timeout.Token)).Status, Is.EqualTo(AgentTurnStatus.Completed));
        Assert.That(ReadMockLog().Where(line => line.StartsWith("codex summary", StringComparison.Ordinal)),
            Is.EqualTo(new[] { "codex summary=auto", "codex summary=none" }));
    }

    [Test]
    public async Task ManagerRunsTwoCodexThreadsConcurrentlyAndPersistsSteeredPrompts()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(_directory.FullName));
        var session = Session(AgentProviderKind.Codex, "codex");
        var provider = AgentProviderDescriptor.Codex with
        {
            Command = session.ExecutablePath,
            Arguments = session.Arguments,
            Environment = session.Environment
        };
        string project = Path.Combine(_directory.FullName, "project.beutl");
        var first = await runtime.CreateThreadAsync(project, provider, "First thread", cancellationToken: _timeout.Token);
        var second = await runtime.CreateThreadAsync(project, provider, "Second thread", cancellationToken: _timeout.Token);
        var firstTurn = new AgentTurnRequest(first.Id, Guid.NewGuid(), "wait");
        var secondTurn = new AgentTurnRequest(second.Id, Guid.NewGuid(), "wait");
        var started = new ConcurrentDictionary<Guid, byte>();
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = s_callbacks with
        {
            Timeline = entry =>
            {
                if (entry is AgentAssistantTextDelta { Text: "waiting" } && started.TryAdd(entry.ThreadId, 0) && started.Count == 2)
                    bothStarted.TrySetResult();
            }
        };

        var firstRun = runtime.RunTurnAsync(project, provider, firstTurn, session.McpServers, callbacks, _timeout.Token);
        var secondRun = runtime.RunTurnAsync(project, provider, secondTurn, session.McpServers, callbacks, _timeout.Token);
        await bothStarted.Task.WaitAsync(_timeout.Token);
        Assert.That(await runtime.SteerTurnAsync(firstTurn with { TurnId = secondTurn.TurnId }, _timeout.Token), Is.False);
        Assert.That(await runtime.SteerTurnAsync(firstTurn with { Text = "Focus on the opening" }, _timeout.Token), Is.True);
        Assert.That((await firstRun).Status, Is.EqualTo(AgentTurnStatus.Completed));
        Assert.That(secondRun.IsCompleted, Is.False);
        Assert.That(await runtime.SteerTurnAsync(secondTurn with { Text = "Focus on the opening" }, _timeout.Token), Is.True);
        Assert.That((await secondRun).Status, Is.EqualTo(AgentTurnStatus.Completed));

        foreach (var turn in new[] { firstTurn, secondTurn })
        {
            var entries = await runtime.LoadTimelineAsync(project, turn.ThreadId, _timeout.Token);
            var users = entries.OfType<AgentUserMessage>().ToArray();
            Assert.That(users.Select(entry => entry.Text), Is.EqualTo(new[] { "wait", "Focus on the opening" }));
            Assert.That(users.Select(entry => entry.TurnId), Is.All.EqualTo(turn.TurnId));
            Assert.That(entries.Last(), Is.TypeOf<AgentTurnCompleted>());
        }
        Assert.That(ReadMockLog().Count(line => line == "turn/steer"), Is.EqualTo(2));
    }

    [Test]
    public async Task ClaudeNormalizesCompactionRetryUsageAndSentAttachments()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        AgentUserAttachment[] attachments = [new(Path.Combine(_directory.FullName, "ref.png"), "Reference", "image/png", "PNG", true)];
        var request = Turn(session, "phase3 metrics") with { Attachments = attachments, IncludeSceneContext = false };
        var result = await bridge.RunTurnAsync(request, _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        var user = timeline.OfType<AgentUserMessage>().Single();
        var completed = timeline.OfType<AgentTurnCompleted>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(user.Attachments, Is.EqualTo(attachments));
            Assert.That(user.IncludeSceneContext, Is.False);
            Assert.That(timeline.OfType<AgentTurnPhaseChanged>().Select(entry => entry.Phase),
                Is.EqualTo(new[] { AgentTurnPhase.Compacting, AgentTurnPhase.Thinking, AgentTurnPhase.Retrying }));
            Assert.That(timeline.OfType<AgentTurnUsageUpdated>().Last().InputTokens, Is.EqualTo(1060));
            Assert.That(timeline.OfType<AgentContextCompacted>(), Has.Exactly(1).Items);
            Assert.That(completed.DurationMs, Is.EqualTo(3420));
            Assert.That(completed.InputTokens, Is.EqualTo(1060));
            Assert.That(completed.OutputTokens, Is.EqualTo(140));
            Assert.That(completed.CachedInputTokens, Is.EqualTo(800));
            Assert.That(completed.Model, Is.EqualTo("claude-opus-test"));
        });
    }

    [Test]
    public async Task CodexNormalizesCompactionRetryAndPerTurnUsageFromCumulativeReports()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var session = Session(AgentProviderKind.Codex, "codex");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        for (int i = 0; i < 2; i++)
        {
            var request = Turn(session, "phase3 metrics");
            var result = await bridge.RunTurnAsync(request, _timeout.Token);
            Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
            var entries = timeline.Where(entry => entry.TurnId == request.TurnId).ToArray();
            var completed = entries.OfType<AgentTurnCompleted>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(entries.OfType<AgentTurnPhaseChanged>().Select(entry => entry.Phase),
                    Does.Contain(AgentTurnPhase.Compacting).And.Contain(AgentTurnPhase.Thinking).And.Contain(AgentTurnPhase.Retrying));
                Assert.That(entries.OfType<AgentErrorNotice>(), Is.Empty);
                Assert.That(entries.OfType<AgentContextCompacted>(), Has.Exactly(1).Items);
                Assert.That(completed.DurationMs, Is.EqualTo(2470));
                Assert.That(completed.InputTokens, Is.EqualTo(300));
                Assert.That(completed.OutputTokens, Is.EqualTo(100));
                Assert.That(completed.CachedInputTokens, Is.EqualTo(170));
                Assert.That(completed.Model, Is.EqualTo("gpt-6.2-sol"));
                Assert.That(completed.ContextUsage, Is.EqualTo(new AgentContextUsage(160, 250_000, 100, 60, 50)));
                Assert.That(entries.OfType<AgentContextUsageUpdated>().Select(entry => entry.Usage.UsedTokens), Does.Contain(240L));
            });
        }
    }

    [Test]
    public async Task ClaudeFallsBackToModelWindowWhenFirstContextUsageRequestTimesOut()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var entries = Capture(bridge);
        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var request = Turn(session, "phase4 usage timeout");
        var response = await bridge.RunTurnAsync(request, _timeout.Token);

        Assert.That(response.Status, Is.EqualTo(AgentTurnStatus.Completed), response.Error);
        Assert.That(ReadMockLog(), Does.Contain("claude get_context_usage"));
        var completed = entries.OfType<AgentTurnCompleted>().Single(entry => entry.TurnId == request.TurnId);
        Assert.That(completed.ContextUsage, Is.EqualTo(new AgentContextUsage(118_000, 1_000_000, 113_000, 5_000, 20_000)));
    }

    [Test]
    public async Task ClaudeUsesTheEffectiveWindowForResultsAndStreamsPerModel()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var entries = Capture(bridge);
        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        foreach (var (suffix, stream, result) in new[]
        {
            ("limited", 200_000, 400_000),
            ("limited", 400_000, 400_000),
            ("timeout", 400_000, 400_000),
            ("switch", 200_000, 1_000_000)
        })
        {
            var request = Turn(session, "phase4 usage " + suffix);
            var response = await bridge.RunTurnAsync(request, _timeout.Token);
            Assert.That(response.Status, Is.EqualTo(AgentTurnStatus.Completed), response.Error);
            var turn = entries.Where(entry => entry.TurnId == request.TurnId);
            Assert.That(turn.OfType<AgentContextUsageUpdated>().First().Usage.ContextWindowTokens, Is.EqualTo(stream), suffix);
            Assert.That(turn.OfType<AgentTurnCompleted>().Single().ContextUsage,
                Is.EqualTo(new AgentContextUsage(118_000, result, 113_000, 5_000, 20_000)), suffix);
        }
        Assert.That(ReadMockLog().Count(line => line == "claude get_context_usage"), Is.EqualTo(4));
    }

    [Test]
    public async Task ClaudeAsksForUncheckedAutoCallsWithoutGrantingSessionAccess()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        AgentPermissionRequest? prompt = null;
        bridge.PermissionHandler = (request, _) =>
        {
            prompt = request;
            return Task.FromResult(AgentPermissionDecision.AllowAlways);
        };
        var session = Session(AgentProviderKind.ClaudeCode, "claude") with { PermissionMode = AgentPermissionMode.Auto };
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var result = await bridge.RunTurnAsync(Turn(session, "unchecked"), _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        Assert.Multiple(() =>
        {
            Assert.That(ReadMockLog(), Does.Contain("claude ask unchecked").And.Contain("updated=undefined"));
            Assert.That(prompt?.Options?.Select(option => option.Decision), Is.EqualTo(new[]
            {
                AgentPermissionDecision.AllowOnce, AgentPermissionDecision.RejectOnce, AgentPermissionDecision.RejectAlways
            }));
        });
    }

    [TestCase("phase4 usage", 150_000)]
    [TestCase("phase4 usage fallback", 200_000)]
    public async Task ClaudeMeasuresTheLatestAssistantRequestAndUpdatesTheWindowFromModelUsage(string text, int window)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var entries = Capture(bridge);
        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var result = await bridge.RunTurnAsync(Turn(session, text), _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        var completed = entries.OfType<AgentTurnCompleted>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(entries.OfType<AgentContextUsageUpdated>().First().Usage.ContextWindowTokens, Is.EqualTo(200_000));
            Assert.That(completed.ContextUsage, Is.EqualTo(new AgentContextUsage(118_000, window, 113_000, 5_000, 20_000)));
            Assert.That(completed.InputTokens, Is.EqualTo(237_000));
        });

        Guid compactId = Guid.NewGuid();
        Assert.That((await bridge.CompactContextAsync(session.ThreadId, compactId, _timeout.Token)).Status,
            Is.EqualTo(AgentCompactionStatus.Completed));
        Assert.That(entries.OfType<AgentUserMessage>().Count(), Is.EqualTo(1));
        Assert.That(entries.OfType<AgentContextUsageUpdated>().Last().Usage,
            Is.EqualTo(new AgentContextUsage(20_000, 150_000, 18_000, 2_000, 3_000)));
        Assert.That(ReadMockLog(), Does.Contain("claude /compact").And.Contain("claude get_context_usage"));
    }

    [Test]
    public async Task AcpPublishesTheLiveWindowAndReportedTokenBreakdown()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var entries = Capture(bridge);
        var session = Session(AgentProviderKind.Acp, "acp");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var result = await bridge.RunTurnAsync(Turn(session, "phase4 usage"), _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        Assert.That(entries.OfType<AgentContextUsageUpdated>().First().Usage, Is.EqualTo(new AgentContextUsage(80_000, 100_000)));
        Assert.That(entries.OfType<AgentTurnCompleted>().Single().ContextUsage,
            Is.EqualTo(new AgentContextUsage(80_000, 100_000, 75_000, 5_000, 28_000)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CompactsCodexOrHandsOffThenClearsTheExternalSession(bool unsupported)
    {
        var store = new AgentThreadStore(_directory.FullName);
        await using var runtime = new AgentRuntimeManager(new WorkerAgentRuntimeBridge(), store);
        var session = Session(AgentProviderKind.Codex, "codex");
        var environment = new Dictionary<string, string>(session.Environment!);
        if (unsupported)
            environment["BEUTL_MOCK_UNSUPPORTED_COMPACT"] = "1";
        var provider = AgentProviderDescriptor.Codex with
        {
            Command = session.ExecutablePath,
            Arguments = session.Arguments,
            Environment = environment
        };
        string project = Path.Combine(_directory.FullName, "project.beutl");
        var ct = _timeout.Token;
        var thread = await runtime.CreateThreadAsync(project, provider, "Cut", cancellationToken: ct);
        var first = await RunTurnAsync(runtime, project, thread.Id, provider, "phase3 metrics", session.McpServers, ct);
        Assert.That(first.Status, Is.EqualTo(AgentTurnStatus.Completed));
        var compacted = await runtime.CompactContextAsync(project, thread.Id, provider, session.McpServers, s_callbacks, ct);
        var entries = await new AgentThreadStore(_directory.FullName).ReadTimelineAsync(project, thread.Id, ct);
        var marker = entries.OfType<AgentCompactionCompleted>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(entries.OfType<AgentCompactionStarted>().Single().TurnId, Is.EqualTo(marker.TurnId));
            Assert.That(entries.OfType<AgentUserMessage>().Single().Text, Is.EqualTo("phase3 metrics"));
            Assert.That(entries.OfType<AgentTurnCompleted>().Single().ContextUsage?.UsedTokens, Is.EqualTo(160));
            Assert.That(marker.UsedHandoff, Is.EqualTo(unsupported));
            Assert.That(marker.ContextUsage?.UsedTokens, Is.EqualTo(unsupported ? (long?)null : 50));
            Assert.That(compacted.ExternalSessionId, Is.EqualTo(unsupported ? null : "codex-saved-session"));
            Assert.That(ReadMockLog(), Does.Contain("thread/compact/start"));
        });

        if (unsupported)
        {
            await RunTurnAsync(runtime, project, thread.Id, provider, "phase4 handoff before clearing", session.McpServers, ct);
            Assert.That(ReadMockLog().Single(line => line.StartsWith("handoff=")), Does.Contain("phase3 metrics"));
        }
        var (cleared, divider) = await runtime.ClearContextAsync(project, thread.Id, ct);
        Assert.That(cleared.ExternalSessionId, Is.Null);
        Assert.That(cleared.RestorePreviousMessages, Is.False);
        Assert.That((await store.ReadTimelineAsync(project, thread.Id, ct)).Last(), Is.EqualTo(divider));
        await RunTurnAsync(runtime, project, thread.Id, provider, "phase4 handoff after clearing", session.McpServers, ct);
        Assert.Multiple(() =>
        {
            Assert.That(ReadMockLog().Last(line => line.StartsWith("handoff=")), Is.EqualTo("handoff=\"phase4 handoff after clearing\""));
            Assert.That(ReadMockLog().Count(line => line == "thread/start"), Is.EqualTo(unsupported ? 3 : 2));
            Assert.That(ReadMockLog(), Does.Not.Contain("thread/resume"));
        });
    }

    [TestCase(AgentProviderKind.Codex, "codex")]
    [TestCase(AgentProviderKind.ClaudeCode, "claude")]
    public async Task ARewoundThreadGoesOnInItsSessionWhereTheLastTurnThatStaysEnded(AgentProviderKind kind, string mockMode)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(_directory.FullName));
        var session = Session(kind, mockMode);
        var provider = (kind == AgentProviderKind.Codex ? AgentProviderDescriptor.Codex : AgentProviderDescriptor.ClaudeCode) with
        {
            Command = session.ExecutablePath,
            Arguments = session.Arguments,
            Environment = session.Environment
        };
        string project = Path.Combine(_directory.FullName, "project.beutl");
        var ct = _timeout.Token;
        var thread = await runtime.CreateThreadAsync(project, provider, "Cut", AgentPermissionMode.Supervised, cancellationToken: ct);
        Task<AgentTurnSummary> Send(string text) => RunTurnAsync(runtime, project, thread.Id, provider, text, session.McpServers, ct);
        await Send("phase4 handoff one");
        var second = await Send("phase4 handoff two");
        var ends = (await runtime.LoadTimelineAsync(project, thread.Id, ct)).OfType<AgentSessionStateChanged>()
            .Where(entry => entry.LastEntryId is not null).ToArray();
        Assert.That(ends.Select(entry => entry.TurnId), Is.Unique.And.Exactly(2).Items);
        Assert.That(ends[0].ExternalSessionId, Is.EqualTo(ends[1].ExternalSessionId));

        // The scene keeps what the second turn edited, so the agent is told of it. It has the first turn in its session.
        var (rewound, _) = await runtime.RewindTurnAsync(project, thread.Id, second.TurnId, ct, ["Element 'Title': added"]);
        Assert.That(rewound.ForkFrom, Is.EqualTo(new AgentSessionPoint(ends[0].ExternalSessionId!, ends[0].LastEntryId!)));
        await Send("phase4 handoff again");
        string prompt = ReadMockLog().Last(line => line.StartsWith("handoff=", StringComparison.Ordinal));
        var after = (await runtime.ListThreadsAsync(project, ct)).Single();
        Assert.Multiple(() =>
        {
            Assert.That(ReadMockLog(), Does.Contain($"fork {ends[0].ExternalSessionId} {ends[0].LastEntryId}"));
            Assert.That(prompt, Does.Contain("[Edits still in the scene]").And.Contain("Element 'Title': added"));
            Assert.That(prompt, Does.Not.Contain("[Earlier conversation]"));
            Assert.That(after.ExternalSessionId, Is.Not.Null.And.Not.EqualTo(ends[0].ExternalSessionId));
            Assert.That((after.ForkFrom, after.RestorePreviousMessages), Is.EqualTo(((AgentSessionPoint?)null, false)));
        });

        // From then on, the thread resumes the session that branched off.
        await runtime.CloseSessionAsync(project, thread.Id, ct);
        await Send("phase4 handoff more");
        Assert.That(ReadMockLog().Last(line => line.StartsWith("handoff=", StringComparison.Ordinal)), Is.EqualTo("handoff=\"phase4 handoff more\""));
        Assert.That(ReadMockLog().Count(line => line.StartsWith("fork ", StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That((await runtime.ListThreadsAsync(project, ct)).Single().ExternalSessionId, Is.EqualTo(after.ExternalSessionId));
    }

    [TestCase(AgentProviderKind.Codex, "codex", "Spark")]
    [TestCase(AgentProviderKind.ClaudeCode, "claude", "Fable")]
    public async Task APlanTellsItsLimitsBeforeAMessageAndAfterEachTurn(AgentProviderKind kind, string mockMode, string model)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(_directory.FullName));
        var session = Session(kind, mockMode);
        AgentProviderDescriptor Provider(string plan, bool startsNoSession = false)
        {
            var environment = new Dictionary<string, string>(session.Environment!) { ["BEUTL_MOCK_PLAN"] = plan };
            if (startsNoSession)
                environment["BEUTL_MOCK_MODEL_DISCOVERY"] = "1";
            return (kind == AgentProviderKind.Codex ? AgentProviderDescriptor.Codex : AgentProviderDescriptor.ClaudeCode) with
            {
                Command = session.ExecutablePath,
                Arguments = session.Arguments,
                Environment = environment
            };
        }
        string project = Path.Combine(_directory.FullName, "project.beutl");
        var ct = _timeout.Token;
        var reset = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var provider = Provider("62");
        AgentUsageLimit[] Limits(double used, bool isReached = false) =>
            [new(used, 300, reset, IsReached: isReached), new(31, 10_080, reset.AddDays(1)), new(4, 10_080, reset.AddDays(1), model)];
        AgentUsageLimit[]? Reported() => runtime.GetUsageLimits(provider.Id)?.Limits.OrderBy(limit => limit.Model).ThenBy(limit => limit.WindowMinutes).ToArray();
        int Asked() => ReadMockLog().Count(line => line is "claude get_usage" or "account/rateLimits/read");

        await runtime.RequestUsageLimitsAsync(Provider("62", startsNoSession: true), cancellationToken: ct);
        await runtime.RequestUsageLimitsAsync(Provider("62", startsNoSession: true), cancellationToken: ct);
        Assert.That((Reported(), Asked()), Is.EqualTo((Limits(62), 1)), "Asked once, without a session.");

        var changed = new SemaphoreSlim(0);
        runtime.UsageLimitsChanged += id => changed.Release(id == provider.Id ? 1 : 0);
        var thread = await runtime.CreateThreadAsync(project, provider, "Cut", AgentPermissionMode.Supervised, cancellationToken: ct);
        await RunTurnAsync(runtime, project, thread.Id, provider, "phase4 handoff", session.McpServers, ct);
        await changed.WaitAsync(ct);
        Assert.That((Reported(), Asked()), Is.EqualTo((Limits(62), 2)));

        // The failure says that a limit stands behind it, and the limits are there by then.
        AgentUsageLimit[]? known = null;
        using var observation = await runtime.ObserveThreadAsync(project, thread.Id, entry =>
        {
            if (entry is AgentTurnFailed)
                known = Reported();
        }, ct);
        var turn = await RunTurnAsync(runtime, project, thread.Id, provider, "limit reached", session.McpServers, ct);
        var stopped = (await runtime.LoadTimelineAsync(project, thread.Id, ct)).Where(entry => entry.TurnId == turn.TurnId).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(turn.Status, Is.EqualTo(AgentTurnStatus.Failed));
            Assert.That(stopped.OfType<AgentTurnFailed>().Single(), Has.Property("DiagnosticKind").EqualTo(AgentDiagnosticKind.RateLimited)
                .And.Property("Error").StartsWith("You've hit your"));
            Assert.That(stopped.OfType<AgentAssistantMessageCompleted>(), Is.Empty, "The agent said nothing.");
            Assert.That(known, Is.EqualTo(Limits(100, isReached: true)));
        });

        if (kind != AgentProviderKind.ClaudeCode)
            return;
        // The failed turn has ended the CLI. It is not started again in the project for that, but where the request says.
        string home = Directory.CreateDirectory(Path.Combine(_directory.FullName, "home")).FullName;
        int asked = Asked();
        await bridge.ReadUsageLimitsAsync(new AgentUsageLimitRequest(
            kind, session.ExecutablePath, home, session.Arguments, Provider("62", startsNoSession: true).Environment, thread.Id), ct);
        // The stand-in writes its log where it runs.
        Assert.That((Asked(), File.ReadAllLines(Path.Combine(home, "mock-agent.log")).Count(line => line == "claude get_usage")), Is.EqualTo((asked, 1)));
    }

    [TestCase(AgentProviderKind.Acp, "acp")]
    [TestCase(AgentProviderKind.ClaudeCode, "claude")]
    public async Task AnAgentTellsWhatItCallsItsSession(AgentProviderKind kind, string mockMode)
    {
        const string variable = "CLAUDE_CONFIG_DIR";
        var session = Session(kind, mockMode);
        string? previous = Environment.GetEnvironmentVariable(variable);
        // The bridge reads there what Claude Code has written.
        Environment.SetEnvironmentVariable(variable, session.Environment![variable]);
        try
        {
            await using var bridge = new WorkerAgentRuntimeBridge();
            var named = new TaskCompletionSource<AgentSessionTitleChanged>(TaskCreationOptions.RunContinuationsAsynchronously);
            var timeline = Capture(bridge);
            bridge.TimelineEventReceived += entry =>
            {
                if (entry is AgentSessionTitleChanged title)
                    named.TrySetResult(title);
            };
            await bridge.OpenSessionAsync(session, _timeout.Token);
            await bridge.RunTurnAsync(Turn(session, "name the session"), _timeout.Token);
            var entry = await named.Task.WaitAsync(_timeout.Token);
            Assert.That((entry.ThreadId, entry.Title), Is.EqualTo((session.ThreadId, "Kissa Mori opener")));
            Assert.That(timeline.OfType<AgentSessionTitleChanged>().Count(), Is.EqualTo(1));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [Test]
    public async Task ClaudeTellsWhatTheUserMayWriteNextWhenItIsAskedTo([Values] bool isAsked)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var session = Session(AgentProviderKind.ClaudeCode, "claude") with { PredictsNextMessage = isAsked };
        var timeline = Capture(bridge);
        var predicted = new TaskCompletionSource<AgentNextMessagePredicted>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.TimelineEventReceived += entry =>
        {
            if (entry is AgentNextMessagePredicted prediction)
                predicted.TrySetResult(prediction);
        };
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var turn = Turn(session, "suggest a prompt");
        await bridge.RunTurnAsync(turn, _timeout.Token);
        var entry = await predicted.Task.WaitAsync(_timeout.Token);
        Assert.Multiple(() =>
        {
            Assert.That((entry.ThreadId, entry.TurnId, entry.Text), Is.EqualTo((session.ThreadId, turn.TurnId, "Now add the credits")));
            Assert.That(ReadMockLog().Contains("claude suggests prompts"), Is.EqualTo(isAsked));
            Assert.That(timeline.OfType<AgentBackgroundWorkChanged>(), Is.Empty, "It is not something the agent does by itself.");
        });
    }

    [Test]
    public async Task AQuestionOutsideOfThreadsHasNoToolsAndLeavesNothing(
        [Values(AgentProviderKind.Acp, AgentProviderKind.Codex, AgentProviderKind.ClaudeCode)] AgentProviderKind kind,
        [Values] bool isSignedIn)
    {
        var session = Session(kind, kind switch
        {
            AgentProviderKind.Acp => "acp",
            AgentProviderKind.Codex => "codex",
            _ => "claude"
        });
        var environment = new Dictionary<string, string>(session.Environment!) { ["BEUTL_MOCK_ANSWER"] = "Kissa Mori opener" };
        if (isSignedIn)
            environment["BEUTL_MOCK_CODEX_ACCOUNT"] = "chatgpt";
        await using var bridge = new WorkerAgentRuntimeBridge();
        string answer = await bridge.GenerateTextAsync(new AgentTextRequest(kind, session.ExecutablePath, session.WorkingDirectory,
            "Name it.", "user: Make an opener", session.Arguments, environment, Model: "cinema"), _timeout.Token);
        Assert.That(answer, Is.EqualTo("Kissa Mori opener"));

        string[] log = ReadMockLog();
        string Logged(string prefix) => log.Single(line => line.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];
        JsonElement Json(string prefix) => JsonSerializer.Deserialize<JsonElement>(Logged(prefix));
        switch (kind)
        {
            // It has no instructions to replace, and is not asked in the thread's own session.
            case AgentProviderKind.Acp:
                Assert.That(Json("asked=").GetString(), Is.EqualTo("Name it.\n\nuser: Make an opener"));
                Assert.That(log, Does.Contain("model-id=cinema"));
                Assert.That(log[^1], Is.EqualTo("session/delete"));
                break;
            case AgentProviderKind.Codex:
                var thread = Json("asked in ");
                var turn = Json("asked=");
                Assert.Multiple(() =>
                {
                    Assert.That(turn.GetProperty("input")[0].GetProperty("text").GetString(), Is.EqualTo("user: Make an opener"));
                    Assert.That(thread.GetProperty("developerInstructions").GetString(), Is.EqualTo("Name it."));
                    foreach (string name in new[] { "ephemeral", "isolatedDynamicTools" })
                        Assert.That(thread.GetProperty(name).GetBoolean(), Is.True, name);
                    Assert.That(thread.GetProperty("sandbox").GetString(), Is.EqualTo("read-only"));
                    Assert.That(thread.GetProperty("approvalPolicy").GetString(), Is.EqualTo("never"));
                    // An API key may not reach the small one.
                    Assert.That(thread.GetProperty("model").GetString(), Is.EqualTo(isSignedIn ? "gpt-6-luna" : "cinema"));
                    Assert.That(turn.TryGetProperty("effort", out var effort) ? effort.GetString() : null, Is.EqualTo(isSignedIn ? "low" : null));
                });
                break;
            default:
                var options = Json("asked in ");
                string arguments = string.Join(' ', options.GetProperty("args").EnumerateArray().Select(value => value.GetString()));
                Assert.Multiple(() =>
                {
                    Assert.That(Json("asked=").GetRawText(), Does.Contain("user: Make an opener"));
                    Assert.That(options.GetProperty("instructions").GetRawText(), Does.Contain("Name it."));
                    Assert.That(options.GetProperty("settings").GetRawText(), Does.Contain("\"disableAllHooks\":true"));
                    Assert.That(arguments, Does.Match("--model[ =]haiku").And.Match("--max-turns[ =]1").And.Match("--setting-sources[ =]user( |$)")
                        .And.Contain("--no-session-persistence").And.Contain("--tools"));
                });
                break;
        }
    }

    [TestCase(AgentProviderKind.Codex, "codex")]
    [TestCase(AgentProviderKind.ClaudeCode, "claude")]
    public async Task ALimitStopsNothingWithPaidUsageAndAnAccountWithoutAPlanHasNone(AgentProviderKind kind, string mockMode)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var request = DiscoveryRequest(kind, mockMode);
        Task<IReadOnlyList<AgentUsageLimit>> Read(string? plan)
        {
            var environment = new Dictionary<string, string>(request.Environment!);
            if (plan is not null)
                environment["BEUTL_MOCK_PLAN"] = plan;
            return bridge.ReadUsageLimitsAsync(new AgentUsageLimitRequest(
                kind, request.ExecutablePath, request.WorkingDirectory, request.Arguments, environment), _timeout.Token);
        }
        var used = await Read("100");
        var paid = await Read("100+credits");
        var none = await Read(null);
        Assert.Multiple(() =>
        {
            Assert.That(used.Where(limit => limit.IsReached).Select(limit => limit.WindowMinutes), Is.EqualTo(new[] { 300 }));
            Assert.That(paid.Select(limit => limit.IsReached), Is.All.False);
            Assert.That(paid.Max(limit => limit.UsedPercent), Is.EqualTo(100));
            Assert.That(none, Is.Empty);
        });
    }

    [TestCase(AgentProviderKind.Codex, "codex")]
    [TestCase(AgentProviderKind.ClaudeCode, "claude")]
    [TestCase(AgentProviderKind.Codex, "codex", "0.142.3")]
    public async Task AThreadWhoseEarlierSessionIsGoneGoesOnWithAnExcerpt(AgentProviderKind kind, string mockMode, string? tooOld = null)
    {
        var store = new AgentThreadStore(_directory.FullName);
        await using var runtime = new AgentRuntimeManager(new WorkerAgentRuntimeBridge(), store);
        var session = Session(kind, mockMode);
        var provider = (kind == AgentProviderKind.Codex ? AgentProviderDescriptor.Codex : AgentProviderDescriptor.ClaudeCode) with
        {
            Command = session.ExecutablePath,
            Arguments = session.Arguments,
            Environment = tooOld is null ? session.Environment
                : new Dictionary<string, string>(session.Environment!) { ["BEUTL_MOCK_CODEX_VERSION"] = tooOld }
        };
        string project = Path.Combine(_directory.FullName, "project.beutl");
        var ct = _timeout.Token;
        var thread = await runtime.CreateThreadAsync(project, provider, "Cut", AgentPermissionMode.Supervised, cancellationToken: ct);
        Guid first = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await store.AppendAsync(project, new AgentTurnStarted(thread.Id, first, now), ct);
        await store.AppendAsync(project, new AgentUserMessage(thread.Id, first, now, "Name the clips"), ct);
        await store.AppendAsync(project, new AgentSessionStateChanged(thread.Id, first, now, AgentSessionState.Open, "gone", "lost-entry"), ct);
        await store.AppendAsync(project, new AgentTurnCompleted(thread.Id, first, now), ct);
        var fork = await runtime.ForkThreadAsync(project, thread.Id, null, "Fork", cancellationToken: ct);
        Assert.That(fork.ForkFrom, Is.EqualTo(new AgentSessionPoint("gone", "lost-entry")));

        var result = await RunTurnAsync(runtime, project, fork.Id, provider, "phase4 handoff", session.McpServers, ct);
        var timeline = await runtime.LoadTimelineAsync(project, fork.Id, ct);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
            Assert.That(ReadMockLog().Contains("fork gone lost-entry"), Is.EqualTo(tooOld is null), "An older Codex would keep every turn.");
            Assert.That(ReadMockLog().Single(line => line.StartsWith("handoff=", StringComparison.Ordinal)),
                Does.Contain("[Earlier conversation]").And.Contain("Name the clips"));
            Assert.That(timeline.OfType<AgentErrorNotice>().Count(), Is.EqualTo(1), "The user reads that the session was lost.");
            Assert.That(timeline.OfType<AgentTurnFailed>(), Is.Empty);
            Assert.That(timeline.OfType<AgentUserMessage>().Count(), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task ClaudeStopsTheMappedBackgroundTaskAndFinishesTheTurn()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.TimelineEventReceived += entry =>
        {
            if (entry is AgentToolCallStarted { ToolCallId: "visible-tool-id", IsBackground: true })
                started.TrySetResult();
        };
        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var request = Turn(session, "stop background task");
        var run = bridge.RunTurnAsync(request, _timeout.Token);
        await started.Task.WaitAsync(_timeout.Token);
        Assert.That(await bridge.StopBackgroundTaskAsync(session.ThreadId, request.TurnId, "visible-tool-id", _timeout.Token),
            Is.EqualTo(AgentBackgroundStopResult.Requested));
        Assert.That((await run).Status, Is.EqualTo(AgentTurnStatus.Completed));
        Assert.That(timeline.OfType<AgentToolCallCompleted>().Single(entry => entry.ToolCallId == "visible-tool-id").Status,
            Is.EqualTo(AgentToolStatus.Cancelled));
        Assert.That(ReadMockLog(), Does.Contain("claude stop_task actual-task-id"));
    }

    [Test]
    public async Task ClaudeGoesOnByItselfInATurnOfItsOwnWhenACommandItLeftRunningEnds()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var requests = new ConcurrentQueue<AgentPermissionRequest>();
        bridge.PermissionHandler = (request, _) =>
        {
            requests.Enqueue(request);
            return Task.FromResult(AgentPermissionDecision.AllowOnce);
        };
        var waits = WaitForWork(bridge, work => work.WaitsForTurn);
        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var first = Turn(session, "leave a command running");
        Assert.That((await bridge.RunTurnAsync(first, _timeout.Token)).Status, Is.EqualTo(AgentTurnStatus.Completed));
        var running = timeline.OfType<AgentBackgroundWorkChanged>().Last();
        Assert.Multiple(() =>
        {
            Assert.That(running.Running, Is.EqualTo(new[] { new AgentBackgroundCall(first.TurnId, "render-call") }));
            Assert.That(running.WaitsForTurn, Is.False);
            Assert.That(timeline.OfType<AgentToolCallCompleted>(), Is.Empty, "The command outlives its turn.");
        });

        var none = Turn(session, "") with { IsContinuation = true };
        int before = timeline.Count;
        Assert.That((await bridge.RunTurnAsync(none, _timeout.Token)).Status, Is.EqualTo(AgentTurnStatus.Completed));
        Assert.That(timeline, Has.Count.EqualTo(before), "There was nothing to go on with yet.");

        File.WriteAllText(Path.Combine(_directory.FullName, "claude-thinks"), "");
        File.WriteAllText(Path.Combine(_directory.FullName, "render-done"), "");
        await waits.WaitAsync(_timeout.Token);
        var ended = timeline.OfType<AgentToolCallCompleted>().Single();
        Assert.Multiple(() =>
        {
            Assert.That((ended.TurnId, ended.ToolCallId, ended.Status), Is.EqualTo((first.TurnId, "render-call", AgentToolStatus.Completed)));
            Assert.That(timeline.OfType<AgentBackgroundWorkChanged>().Select(work => work.HasWork), Is.All.True,
                "The session is not idle between the end of the command and what the agent does then.");
            Assert.That(ReadMockLog(), Has.None.StartsWith("claude went on"), "Its tools wait for the turn that records what they edit.");
        });

        File.WriteAllText(Path.Combine(_directory.FullName, "claude-thought"), "");
        var idle = WaitForWork(bridge, work => !work.HasWork);
        var next = Turn(session, "") with { IsContinuation = true };
        Assert.That((await bridge.RunTurnAsync(next, _timeout.Token)).Status, Is.EqualTo(AgentTurnStatus.Completed));
        Assert.That(timeline.OfType<AgentBackgroundWorkChanged>().Last().WaitsForTurn, Is.False);
        await idle.WaitAsync(_timeout.Token);
        var entries = timeline.Where(entry => entry.TurnId == next.TurnId).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(entries.First(), Is.TypeOf<AgentTurnStarted>().With.Property(nameof(AgentTurnStarted.IsContinuation)).True);
            Assert.That(entries.OfType<AgentUserMessage>(), Is.Empty);
            Assert.That(entries.OfType<AgentToolCallCompleted>().Single().Outputs!.Single().Text, Is.EqualTo("Placed the render"));
            Assert.That(entries.OfType<AgentAssistantMessageCompleted>().Single().Text, Is.EqualTo("The render is in the scene."));
            Assert.That(requests.Single().TurnId, Is.EqualTo(next.TurnId));
            Assert.That(entries.OfType<AgentTurnCompleted>().Single().ContextUsage?.UsedTokens, Is.EqualTo(39),
                "The totals by model are those of the whole session.");
            Assert.That(ReadMockLog().Count(line => line.StartsWith("claude initialize") || line.StartsWith("claude resume")), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AClaudeTurnWaitsForTheAnswerToAMessageThatCameAsItWasAboutToEnd()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.TimelineEventReceived += entry =>
        {
            if (entry is AgentTurnPhaseChanged { Phase: AgentTurnPhase.RunningTool, ToolName: "Agent" })
                File.WriteAllText(Path.Combine(_directory.FullName, "review-stopped"), "");
            else if (entry is AgentToolCallCompleted { Status: AgentToolStatus.Cancelled })
                stopped.TrySetResult();
        };
        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var turn = Turn(session, "leave an agent working");
        var running = bridge.RunTurnAsync(turn, _timeout.Token);
        await stopped.Task.WaitAsync(_timeout.Token);
        Assert.That(await bridge.SteerTurnAsync(turn with { Text = "answer after a while" }, _timeout.Token), Is.True);
        Assert.That((await running).Status, Is.EqualTo(AgentTurnStatus.Completed));
        Assert.That(timeline.Where(entry => entry is AgentAssistantMessageCompleted or AgentTurnCompleted).TakeLast(2).Select(entry => entry.GetType()),
            Is.EqualTo(new[] { typeof(AgentAssistantMessageCompleted), typeof(AgentTurnCompleted) }));
        Assert.That(timeline.OfType<AgentAssistantMessageCompleted>().Last().Text, Is.EqualTo("Single reply after thinking"));
    }

    [Test]
    public async Task AMessageTakesWhatClaudeDoesByItself()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        bridge.PermissionHandler = (_, _) => Task.FromResult(AgentPermissionDecision.AllowOnce);
        var waits = WaitForWork(bridge, work => work.WaitsForTurn);
        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        await bridge.RunTurnAsync(Turn(session, "leave a command running"), _timeout.Token);
        File.WriteAllText(Path.Combine(_directory.FullName, "render-done"), "");
        await waits.WaitAsync(_timeout.Token);

        var message = Turn(session, "say hello");
        Assert.That((await bridge.RunTurnAsync(message, _timeout.Token)).Status, Is.EqualTo(AgentTurnStatus.Completed));
        var entries = timeline.Where(entry => entry.TurnId == message.TurnId).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(entries.OfType<AgentAssistantMessageCompleted>().Select(entry => entry.Text),
                Does.Contain("The render is in the scene.").And.Contain("Hello again"));
            Assert.That(entries.OfType<AgentTurnCompleted>().Count(), Is.EqualTo(1));
            Assert.That(entries.Last(), Is.TypeOf<AgentTurnCompleted>());
        });

        var late = Turn(session, "") with { IsContinuation = true };
        await bridge.RunTurnAsync(late, _timeout.Token);
        Assert.That(timeline.Where(entry => entry.TurnId == late.TurnId), Is.Empty);
    }

    [Test]
    public async Task WhatIsToDoForClaudeIsThePlanOfEachTurnThatChangesIt()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        async Task<string[]> RunAsync(string text)
        {
            var turn = Turn(session, text);
            await bridge.RunTurnAsync(turn, _timeout.Token);
            return [.. timeline.OfType<AgentPlanUpdated>().Where(plan => plan.TurnId == turn.TurnId)
                .Select(plan => string.Join(", ", plan.Steps.Select(step => $"{step.Text}: {step.Status}")))];
        }

        Assert.That(await RunAsync("plan the teaser"), Is.EqualTo(new[]
        {
            "Cut the clips: Pending",
            "Cut the clips: Pending, Add the title: Pending",
            "Cut the clips: InProgress, Add the title: Pending",
            "Cut the clips: Completed, Add the title: Pending",
            "Cut the clips: Completed, Add the title and the date: Pending"
        }));
        // The CLI starts anew after a failure, and the plan goes on.
        Assert.That(await RunAsync("limit reached"), Is.Empty);
        Assert.That(await RunAsync("go on with the teaser"), Is.EqualTo(new[] { "Cut the clips: Completed, Add the title and the date: Completed" }));
        Assert.That(ReadMockLog().Count(line => line.StartsWith("claude resume", StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That(await RunAsync("change the title of the teaser"), Is.EqualTo(new[]
        {
            "Add the title and the date: InProgress", "Add the title and the date: Completed"
        }));
        // What is done by then is not a part of the next plan.
        Assert.That(await RunAsync("plan the trailer"), Is.EqualTo(new[]
        {
            "Pick the music: Pending", "Pick the music: Pending, Watch the clips: InProgress", "Pick the music: Pending", ""
        }));
        Assert.That(await RunAsync("plan the credits"), Is.EqualTo(new[] { "List the names: Completed, Let them roll: InProgress" }));

        Assert.That(timeline.Where(entry => entry is AgentToolCallStarted or AgentToolCallCompleted), Is.Empty, "The plan shows what the calls do.");
        Assert.That(ReadMockLog().Where(line => line.StartsWith("claude todo", StringComparison.Ordinal)),
            Is.EqualTo(Enumerable.Repeat("claude todo, hook=none", 5)), "They need no permission in the supervised mode.");
    }

    [Test]
    public async Task AClaudeTurnGoesOnUntilItsSubagentsHaveEnded()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.TimelineEventReceived += entry =>
        {
            if (entry is AgentTurnPhaseChanged { Phase: AgentTurnPhase.RunningTool, ToolName: "Agent" })
                idle.TrySetResult();
        };
        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var turn = Turn(session, "leave an agent working");
        var run = bridge.RunTurnAsync(turn, _timeout.Token);
        await idle.Task.WaitAsync(_timeout.Token);
        Assert.That(run.IsCompleted, Is.False, "The subagent can still edit the scene and ask for approvals.");

        File.WriteAllText(Path.Combine(_directory.FullName, "review-done"), "");
        Assert.That((await run).Status, Is.EqualTo(AgentTurnStatus.Completed));
        var completed = timeline.OfType<AgentTurnCompleted>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(timeline.OfType<AgentAssistantMessageCompleted>().Select(entry => entry.Text),
                Is.EqualTo(new[] { "The reviewer is at work.", "The second shot is too long", "The review is done." }));
            Assert.That(timeline.OfType<AgentToolCallCompleted>().Single().TurnId, Is.EqualTo(turn.TurnId));
            Assert.That((completed.InputTokens, completed.OutputTokens), Is.EqualTo((30, 12)));
            Assert.That(completed.DurationMs, Is.Null, "The CLI measures only its last turn.");
            Assert.That(timeline.OfType<AgentBackgroundWorkChanged>().Where(work => work.HasWork), Is.Empty);
        });
    }

    private async Task WaitForPendingContextQuery()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        while (!File.Exists(Path.Combine(_directory.FullName, "context-pending")))
            await timer.WaitForNextTickAsync(_timeout.Token);
    }

    [Test]
    public async Task ClaudeAnswersInputAcceptedDuringContextQuery()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var turn = Turn(session, "phase4 usage timeout");
        var running = bridge.RunTurnAsync(turn, _timeout.Token);
        await WaitForPendingContextQuery();

        Assert.That(await bridge.SteerTurnAsync(turn with { Text = "say hello" }, _timeout.Token), Is.True);
        Assert.That((await running).Status, Is.EqualTo(AgentTurnStatus.Completed));
        Assert.That(timeline.OfType<AgentAssistantMessageCompleted>().Last().Text, Is.EqualTo("Hello again"));
    }

    [TestCase("work until interrupted")]
    [TestCase("phase4 usage timeout")]
    public async Task CancellingAClaudeTurnKeepsTheSessionAndItsCommands(string prompt)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var working = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.TimelineEventReceived += entry =>
        {
            if (entry is AgentAssistantMessageCompleted { Text: "Working" })
                working.TrySetResult();
        };
        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var first = Turn(session, "leave a command running");
        await bridge.RunTurnAsync(first, _timeout.Token);
        var stopped = Turn(session, prompt);
        var run = bridge.RunTurnAsync(stopped, _timeout.Token);
        if (prompt == "phase4 usage timeout")
            await WaitForPendingContextQuery();
        else
            await working.Task.WaitAsync(_timeout.Token);
        await bridge.CancelTurnAsync(session.ThreadId, stopped.TurnId, _timeout.Token);
        Assert.That((await run).Status, Is.EqualTo(AgentTurnStatus.Cancelled));

        await bridge.OpenSessionAsync(session, _timeout.Token);
        Assert.That((await bridge.RunTurnAsync(Turn(session, "say hello"), _timeout.Token)).Status, Is.EqualTo(AgentTurnStatus.Completed));
        Assert.Multiple(() =>
        {
            Assert.That(timeline.OfType<AgentToolCallCompleted>(), Is.Empty, "The command goes on.");
            Assert.That(timeline.OfType<AgentTurnCancelled>().Single().TurnId, Is.EqualTo(stopped.TurnId));
            Assert.That(ReadMockLog().Count(line => line.StartsWith("claude initialize") || line.StartsWith("claude resume")), Is.EqualTo(1));
        });

        Assert.That(await bridge.StopBackgroundTaskAsync(session.ThreadId, first.TurnId, "render-call", _timeout.Token),
            Is.EqualTo(AgentBackgroundStopResult.Requested));
        Assert.That(timeline.OfType<AgentToolCallCompleted>().Single().Status, Is.EqualTo(AgentToolStatus.Cancelled));
        Assert.That(timeline.OfType<AgentBackgroundWorkChanged>().Last().Running, Is.Empty);
    }

    [Test]
    public async Task ClaudeTakesChangedSettingsWithoutLosingItsCommandsWhichEndWithTheSession()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var session = Session(AgentProviderKind.ClaudeCode, "claude") with { Model = "opus", ReasoningEffort = "high" };
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var first = Turn(session, "leave a command running");
        await bridge.RunTurnAsync(first, _timeout.Token);

        var changed = session with { Model = "sonnet", ReasoningEffort = null, PermissionMode = AgentPermissionMode.AutoAcceptEdits };
        Assert.That((await bridge.OpenSessionAsync(changed, _timeout.Token)).IsNewSession, Is.False);
        // Full access is only for a CLI that was started with it. This one asks, and Beutl allows everything.
        await bridge.SetPermissionModeAsync(session.ThreadId, AgentPermissionMode.FullAccess, _timeout.Token);
        Assert.Multiple(() =>
        {
            Assert.That(ReadMockLog(), Does.Contain("claude set_model sonnet").And.Contain("claude set_permission_mode acceptEdits")
                .And.Contain("claude apply_flag_settings {\"effortLevel\":null}").And.Contain("claude set_permission_mode default"));
            Assert.That(timeline.OfType<AgentToolCallCompleted>(), Is.Empty);
        });

        await bridge.CloseSessionAsync(session.ThreadId, _timeout.Token);
        var ended = timeline.OfType<AgentToolCallCompleted>().Single();
        Assert.Multiple(() =>
        {
            Assert.That((ended.TurnId, ended.ToolCallId, ended.Status), Is.EqualTo((first.TurnId, "render-call", AgentToolStatus.Cancelled)));
            Assert.That(timeline.OfType<AgentBackgroundWorkChanged>().Last().HasWork, Is.False);
            Assert.That(timeline.Last(), Is.TypeOf<AgentSessionStateChanged>());
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ClaudeForgetsWhatWasAllowedForTheSessionOnceThePermissionModeChanges(bool hasCommand)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        bridge.PermissionHandler = (_, _) => Task.FromResult(AgentPermissionDecision.AllowAlways);
        var waits = WaitForWork(bridge, work => work.WaitsForTurn);
        var session = Session(AgentProviderKind.ClaudeCode, "claude") with { PermissionMode = AgentPermissionMode.Auto };
        await bridge.OpenSessionAsync(session, _timeout.Token);
        if (hasCommand)
            await bridge.RunTurnAsync(Turn(session, "leave a command running"), _timeout.Token);
        Assert.That((await bridge.RunTurnAsync(Turn(session, "exercise"), _timeout.Token)).Status, Is.EqualTo(AgentTurnStatus.Completed));

        await bridge.SetPermissionModeAsync(session.ThreadId, AgentPermissionMode.AutoAcceptEdits, _timeout.Token);
        if (hasCommand)
        {
            File.WriteAllText(Path.Combine(_directory.FullName, "render-done"), "");
            await waits.WaitAsync(_timeout.Token);
            await bridge.RunTurnAsync(Turn(session, "") with { IsContinuation = true }, _timeout.Token);
            Assert.That(ReadMockLog(), Does.Contain("claude went on, hook=ask"), "It asks for each call, as the command keeps it from starting anew.");
        }
        Assert.That((await bridge.RunTurnAsync(Turn(session, "say hello"), _timeout.Token)).Status, Is.EqualTo(AgentTurnStatus.Completed));
        Assert.That(ReadMockLog().Count(line => line.StartsWith("claude initialize") || line.StartsWith("claude resume")), Is.EqualTo(2),
            "Only a new process forgets it.");
    }

    [Test]
    public async Task SkipsAnUnreadableEventAndKeepsEveryThreadRunning()
    {
        var diagnostics = new WorkerDiagnostics();
        await using var bridge = new WorkerAgentRuntimeBridge(logger: diagnostics);
        var timeline = Capture(bridge);
        var health = await bridge.PingAsync(_timeout.Token);
        var other = Session(AgentProviderKind.Codex, "codex");
        await bridge.OpenSessionAsync(other, _timeout.Token);
        var waiting = WaitForDelta(bridge, "waiting");
        var otherTurn = Turn(other, "wait");
        var otherRun = bridge.RunTurnAsync(otherTurn, _timeout.Token);
        await waiting.WaitAsync(_timeout.Token);

        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var result = await bridge.RunTurnAsync(Turn(session, "unknown task status"), _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        Assert.That(await bridge.SteerTurnAsync(otherTurn with { Text = "Focus on the opening" }, _timeout.Token), Is.True);
        Assert.That((await otherRun).Status, Is.EqualTo(AgentTurnStatus.Completed));
        Assert.Multiple(() =>
        {
            Assert.That(timeline.OfType<AgentToolCallStarted>().Single(entry => entry.ToolCallId == "future-tool").IsBackground, Is.True);
            Assert.That(timeline.OfType<AgentToolCallCompleted>().Where(entry => entry.ToolCallId == "future-tool"), Is.Empty);
            Assert.That(timeline.OfType<AgentAssistantMessageCompleted>().Single(entry => entry.ThreadId == session.ThreadId).Text,
                Is.EqualTo("Single reply after thinking"));
            Assert.That(diagnostics.Lines, Has.Some.Contains("toolCallCompleted"));
        });
        Assert.That((await bridge.PingAsync(_timeout.Token)).ProcessId, Is.EqualTo(health.ProcessId));
    }

    [Test]
    public async Task LogsAnUnreadableEventByItsTypeNameOnly()
    {
        var diagnostics = new WorkerDiagnostics();
        await using var bridge = new WorkerAgentRuntimeBridge(logger: diagnostics);
        using var named = JsonDocument.Parse("""{"type":"futureEvent","text":"private prompt"}""");
        using var shaped = JsonDocument.Parse("""{"type":{"text":"private prompt"}}""");

        bridge.OnNotification("agent/event", named.RootElement);
        bridge.OnNotification("agent/event", shaped.RootElement);
        var error = Assert.Catch(() => AgentJson.Read<AgentTimelineEvent>(shaped.RootElement));
        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.Lines, Has.Exactly(2).Contains("Skipped an agent event"));
            Assert.That(diagnostics.Lines, Has.Some.Contains("futureEvent"));
            Assert.That(diagnostics.Lines, Has.None.Contains("private prompt"));
            Assert.That(error!.Message, Does.Not.Contain("private prompt"));
        });
    }

    [Test]
    public async Task ClaudeSteersStreamingInputAndCorrelatesThinkingWithOneReply()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var entries = Capture(bridge);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.TimelineEventReceived += entry =>
        {
            if (entry is AgentReasoningDelta { Text: "Waiting for a steer" })
                waiting.TrySetResult();
        };

        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var turn = Turn(session, "wait to steer");
        var running = bridge.RunTurnAsync(turn, _timeout.Token);
        await waiting.Task.WaitAsync(_timeout.Token);
        var models = await bridge.ListModelsAsync(DiscoveryRequest(AgentProviderKind.ClaudeCode, "claude"), _timeout.Token);
        Assert.That(models.Single().ResolvedModelId, Is.EqualTo("claude-opus-test"));
        Assert.That(await bridge.SteerTurnAsync(turn with { Text = "Keep only the title" }, _timeout.Token), Is.True);
        var result = await running;
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        var delta = entries.OfType<AgentAssistantTextDelta>().Single();
        var completed = entries.OfType<AgentAssistantMessageCompleted>().Single();
        Assert.That(completed.Text, Is.EqualTo("Single reply after thinking"));
        Assert.That(completed.MessageId, Is.EqualTo(delta.MessageId));
        Assert.That(entries.OfType<AgentUserMessage>().Select(entry => entry.Text), Is.EqualTo(new[] { "wait to steer", "Keep only the title" }));
        Assert.That(entries.OfType<AgentTurnCompleted>().Count(), Is.EqualTo(1));
        Assert.That(ReadMockLog(), Does.Contain("claude steer"));
        await bridge.CloseSessionAsync(session.ThreadId, _timeout.Token);
    }

    [Test]
    public async Task ClaudeUsesExplicitExecutableAndTranslatesSdkStream()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var hostRequests = new ConcurrentQueue<AgentPermissionRequest>();
        bridge.PermissionHandler = (request, _) =>
        {
            hostRequests.Enqueue(request);
            return Task.FromResult(AgentPermissionDecision.AllowOnce);
        };

        var health = await bridge.PingAsync(_timeout.Token);
        var session = Session(AgentProviderKind.ClaudeCode, "claude") with { ReasoningEffort = "high" };
        await Assert.ThatAsync(async () =>
            await bridge.OpenSessionAsync(session with { ExecutablePath = health.NodeExecutablePath }, _timeout.Token),
            Throws.TypeOf<AgentRpcException>());
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var result = await bridge.RunTurnAsync(Turn(session, "exercise"), _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        Assert.Multiple(() =>
        {
            var streamed = timeline.OfType<AgentAssistantTextDelta>().ToArray();
            var completed = timeline.OfType<AgentAssistantMessageCompleted>().ToArray();
            Assert.That(streamed.Select(message => message.Text), Is.EqualTo(new[] { "hello from Claude", "more from Claude" }));
            Assert.That(streamed.Select(message => message.MessageId), Is.Unique);
            Assert.That(completed.Select(message => message.MessageId), Is.EqualTo(streamed.Select(message => message.MessageId)));
            Assert.That(timeline.OfType<AgentToolCallCompleted>().Single().Outputs!.Single().Text, Is.EqualTo("created"));
            Assert.That(hostRequests.Single().McpServerName, Is.EqualTo("beutl"));
            Assert.That(timeline.OfType<AgentPermissionResolved>().Single().Decision, Is.EqualTo(AgentPermissionDecision.AllowOnce));
        });
        string? saved = timeline.OfType<AgentSessionStateChanged>().Last().ExternalSessionId;
        Assert.That(saved, Is.Not.Null);

        await bridge.CloseSessionAsync(session.ThreadId, _timeout.Token);
        await bridge.OpenSessionAsync(session with { ExternalSessionId = saved }, _timeout.Token);
        timeline.Clear();
        var thinkingResult = await bridge.RunTurnAsync(Turn(session, "thinking before text"), _timeout.Token);
        Assert.That(thinkingResult.Status, Is.EqualTo(AgentTurnStatus.Completed), thinkingResult.Error);
        Assert.Multiple(() =>
        {
            var streamed = timeline.OfType<AgentAssistantTextDelta>().Single();
            var completed = timeline.OfType<AgentAssistantMessageCompleted>().Single();
            Assert.That(streamed.Text, Is.EqualTo("Single reply after thinking"));
            Assert.That(completed.Text, Is.EqualTo("Single reply after thinking"));
            Assert.That(completed.MessageId, Is.EqualTo(streamed.MessageId));
        });

        await bridge.CloseSessionAsync(session.ThreadId, _timeout.Token);
        await bridge.OpenSessionAsync(session with { ExternalSessionId = saved }, _timeout.Token);
        bridge.PermissionHandler = (_, _) => Task.FromResult(AgentPermissionDecision.RejectAlways);
        var resumed = await bridge.RunTurnAsync(Turn(session, "reject"), _timeout.Token);
        Assert.That(resumed.Status, Is.EqualTo(AgentTurnStatus.Completed), resumed.Error);
        Assert.That(timeline.OfType<AgentToolCallCompleted>().Last().Status, Is.EqualTo(AgentToolStatus.Failed));
        Assert.That(timeline.OfType<AgentPermissionResolved>().Last().Decision, Is.EqualTo(AgentPermissionDecision.RejectAlways));
        Assert.That(ReadMockLog(), Does.Contain("claude initialize").And.Contain($"claude resume={saved}").And.Contain("claude effort=high"));
    }

    [TestCase(AgentPermissionMode.Auto)]
    [TestCase(AgentPermissionMode.FullAccess)]
    public async Task ClaudeRoundsTripsMultiSelectAndReportsSubagentAndBackgroundActivity(AgentPermissionMode mode)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        bridge.QuestionHandler = (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(
            new Dictionary<string, string[]> { ["0"] = ["Intro", "Credits", "Interview"], ["1"] = ["City at night"] });
        var session = Session(AgentProviderKind.ClaudeCode, "claude") with { PermissionMode = mode };
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var result = await bridge.RunTurnAsync(Turn(session, "rich interaction"), _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);

        var questions = timeline.OfType<AgentUserQuestionRequested>().Single().Request.Questions;
        Assert.Multiple(() =>
        {
            Assert.That(questions[0].Header, Is.EqualTo("Sections"));
            Assert.That(questions[0].MultiSelect, Is.True);
            Assert.That(questions[0].IsOther, Is.True);
            Assert.That(questions[0].Options![0], Is.EqualTo(new AgentQuestionOption("Intro", "Open with a title")));
            Assert.That(questions[1].MultiSelect, Is.False);
            Assert.That(timeline.OfType<AgentUserQuestionResolved>().Single().Answered, Is.True);
            Assert.That(timeline.OfType<AgentComposerSuggestionsChanged>().Single().Suggestions,
                Does.Contain(new AgentComposerSuggestion("look-chain", null, AgentComposerSuggestionKind.Skill, Source: "claude")));
            Assert.That(timeline.OfType<AgentToolCallStarted>().Single(item => item.ToolCallId == "claude-agent").Subagent,
                Is.EqualTo(new AgentSubagent("scene-reviewer", "Review shots")));
            Assert.That(timeline.OfType<AgentReasoningDelta>().Single().ParentToolCallId, Is.EqualTo("claude-agent"));
            Assert.That(timeline.OfType<AgentAssistantTextDelta>().Single().ParentToolCallId, Is.EqualTo("claude-agent"));
            Assert.That(timeline.OfType<AgentAssistantMessageCompleted>().Single().ParentToolCallId, Is.EqualTo("claude-agent"));
            Assert.That(timeline.OfType<AgentToolCallStarted>().Single(item => item.ToolCallId == "claude-read").ParentToolCallId, Is.EqualTo("claude-agent"));
            Assert.That(timeline.OfType<AgentToolCallUpdated>().Single(item => item.ToolCallId == "claude-read").ParentToolCallId, Is.EqualTo("claude-agent"));
            Assert.That(timeline.OfType<AgentToolCallCompleted>().Single(item => item.ToolCallId == "claude-read").ParentToolCallId, Is.EqualTo("claude-agent"));
            var background = timeline.OfType<AgentToolCallStarted>().Single(item => item.IsBackground);
            Assert.That(background.BackgroundTitle, Is.EqualTo("render-preview"));
            Assert.That(timeline.OfType<AgentToolCallUpdated>().Single(item => item.ToolCallId == background.ToolCallId).Message, Is.EqualTo("Rendering frames"));
            Assert.That(timeline.OfType<AgentToolCallCompleted>().Single(item => item.ToolCallId == background.ToolCallId).Outputs!.Single().Text,
                Is.EqualTo("Rendered 12 frames"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CodexRendersCollaborationAndInvokesSkillsWhenSupported(bool unsupportedSkills)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var session = Session(AgentProviderKind.Codex, "codex") with
        {
            Environment = new Dictionary<string, string> { ["BEUTL_MOCK_UNSUPPORTED_SKILLS"] = unsupportedSkills ? "1" : "0" }
        };
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var suggestions = await bridge.ListComposerSuggestionsAsync(new(session.Provider, session.ExecutablePath, session.WorkingDirectory,
            session.Arguments, session.Environment, session.ThreadId), _timeout.Token);
        Assert.That(suggestions, Has.Count.EqualTo(unsupportedSkills ? 0 : 1));
        if (!unsupportedSkills)
            Assert.That(suggestions.Single().Name, Is.EqualTo("editing-notes"));
        var result = await bridge.RunTurnAsync(Turn(session, "$editing-notes inspect the scene"), _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        Assert.Multiple(() =>
        {
            Assert.That(timeline.OfType<AgentToolCallStarted>().First(item => item.ToolCallId == "collab-spawn").Subagent,
                Is.EqualTo(new AgentSubagent("reviewer", "Review the video")));
            Assert.That(timeline.OfType<AgentToolCallStarted>().First(item => item.IsBackground).ParentToolCallId, Is.EqualTo("collab-spawn"));
            Assert.That(timeline.OfType<AgentToolCallUpdated>().Single(item => item.ToolCallId == "child-command").ParentToolCallId, Is.EqualTo("collab-spawn"));
            Assert.That(timeline.OfType<AgentReasoningDelta>().Single().ParentToolCallId, Is.EqualTo("collab-spawn"));
            Assert.That(timeline.OfType<AgentAssistantMessageCompleted>().Select(item => (item.Text, item.ParentToolCallId)),
                Is.EqualTo(new[] { ("Subagent output", "collab-spawn"), ("Main output", (string?)null) }));
            Assert.That(timeline.OfType<AgentToolCallCompleted>().Single(item => item.ToolCallId == "collab-wait").ParentToolCallId, Is.EqualTo("collab-spawn"));
            Assert.That(timeline.OfType<AgentToolCallCompleted>().Single(item => item.ToolCallId == "collab-spawn").Outputs!.Single().Text,
                Is.EqualTo("Review finished"));
        });
    }

    [Test]
    public async Task ProvidersDiscoverCommandsAndSkillsWithoutSendingAPrompt()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var claude = await bridge.ListComposerSuggestionsAsync(SuggestionRequest(AgentProviderKind.ClaudeCode, "claude"), _timeout.Token);
        var codex = await bridge.ListComposerSuggestionsAsync(SuggestionRequest(AgentProviderKind.Codex, "codex"), _timeout.Token);
        var acp = await bridge.ListComposerSuggestionsAsync(SuggestionRequest(AgentProviderKind.Acp, "acp"), _timeout.Token);
        Assert.Multiple(() =>
        {
            Assert.That(claude, Is.EquivalentTo(new AgentComposerSuggestion[]
            {
                new("compact", "Summarize the conversation", AgentComposerSuggestionKind.Command, "<focus>", "claude"),
                new("shot-review", "Review the timeline shots", AgentComposerSuggestionKind.Skill, "<scene>", "claude")
            }));
            Assert.That(codex.Single(), Is.EqualTo(new AgentComposerSuggestion("editing-notes", "Follow the scene editing guide",
                AgentComposerSuggestionKind.Skill, Source: "repo")));
            Assert.That(acp.Single(), Is.EqualTo(new AgentComposerSuggestion("build-plan", "Draft an edit plan",
                AgentComposerSuggestionKind.Command, "<scene>", "acp")));
            Assert.That(ReadMockLog(), Does.Contain("skills/list").And.Not.Contain("thread/start").And.Not.Contain("claude prompt"));
        });
    }

    [Test]
    public async Task AcpNestedSessionsScopeToolsMessagesAndStatePatches()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        int permissions = 0;
        bridge.PermissionHandler = (_, _) =>
        {
            Interlocked.Increment(ref permissions);
            return Task.FromResult(AgentPermissionDecision.AllowOnce);
        };
        var session = Session(AgentProviderKind.Acp, "acp");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var result = await bridge.RunTurnAsync(Turn(session, "nested"), _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        Assert.That(ReadMockLog(), Does.Contain("subagents enabled"));
        // The child's request at the end of the turn is the user's to answer.
        Assert.That(permissions, Is.EqualTo(1));
        const string a = "subagent:child-a", b = "subagent:child-b";
        var starts = timeline.OfType<AgentToolCallStarted>().ToArray();
        var first = starts.Where(row => row.ToolCallId == a).ToArray();
        Assert.That(first.Select(row => row.ParentToolCallId), Is.EqualTo(new string?[] { null, "same", "same" }));
        Assert.That(first.Select(row => row.BackgroundTitle), Is.EqualTo(new[] { "Timing", "Timing", "" }));
        Assert.That(first.Last().Subagent?.Description, Is.Empty);
        var second = starts.Single(row => row.ToolCallId == b);
        Assert.That(second.IsBackground, Is.True);
        Assert.That(second.ParentToolCallId, Is.EqualTo("same"));
        Assert.That(second.BackgroundTitle, Is.EqualTo("Layout"));
        Assert.That(second.Subagent?.Role, Is.EqualTo("Layers"));
        Assert.That(starts.Any(row => row.ToolCallId == "same" && row.BackgroundTitle == "Review" && !row.IsBackground), Is.True);
        var completed = timeline.OfType<AgentToolCallCompleted>().ToArray();
        var nested = completed.Single(row => row.ToolCallId == "subagent:nested");
        Assert.That(starts.Where(row => row.ToolCallId == nested.ToolCallId).Select(row => row.ParentToolCallId),
            Is.EqualTo(new[] { a, nested.ParentToolCallId }));
        Assert.That(nested.Status, Is.EqualTo(AgentToolStatus.Failed));
        Assert.That(nested.Outputs!.Single().Text, Is.EqualTo("Read failed"));
        Assert.That(nested.ParentToolCallId, Is.EqualTo(starts.Single(row => row.ParentToolCallId == a && row.ToolName == "Read").ToolCallId));
        Assert.That(completed.Single(row => row.ToolCallId == a).Status, Is.EqualTo(AgentToolStatus.Completed));
        Assert.That(completed.Single(row => row.ToolCallId == b).Status, Is.EqualTo(AgentToolStatus.Cancelled));
        Assert.That(timeline.OfType<AgentToolCallUpdated>().Where(row => row.ToolCallId == a).Select(row => row.Status),
            Is.EqualTo(new[] { AgentToolStatus.Running, AgentToolStatus.Running, AgentToolStatus.Pending,
                AgentToolStatus.Pending, AgentToolStatus.Running, AgentToolStatus.Pending }));
        Assert.That(timeline.OfType<AgentPlanUpdated>(), Is.Empty);
        Assert.That(timeline.OfType<AgentAssistantTextDelta>().Select(row => (row.ParentToolCallId, row.Text)),
            Is.EqualTo(new (string?, string)[] { (null, "Parent "), (a, "A"), (b, "B"), (a, "Done"), (null, "answer") }));
        var messages = timeline.OfType<AgentAssistantMessageCompleted>();
        Assert.That(messages.Single(row => row.ParentToolCallId == null).Text, Is.EqualTo("Parent answer"));
        Assert.That(messages.Where(row => row.ParentToolCallId == a).Select(row => row.Text), Is.EqualTo(new[] { "A", "Done" }));
        Assert.That(messages.Single(row => row.ParentToolCallId == b).Text, Is.EqualTo("B"));
        foreach (string id in new[] { a, b })
        {
            var tool = starts.Single(row => row.ParentToolCallId == id && row.ToolName == "Read");
            Assert.That(tool.ToolCallId, Is.Not.EqualTo("same"));
            Assert.That(completed.Single(row => row.ToolCallId == tool.ToolCallId).ParentToolCallId, Is.EqualTo(id));
            Assert.That(timeline.OfType<AgentReasoningDelta>().Single(row => row.ParentToolCallId == id).Text,
                Is.EqualTo("Think " + id["subagent:".Length..]));
        }
    }

    [Test]
    public async Task AcpAsksTheUserForAChildsPermission()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var requests = new ConcurrentQueue<AgentPermissionRequest>();
        bridge.PermissionHandler = (request, _) =>
        {
            requests.Enqueue(request);
            return Task.FromResult(requests.Count == 1 ? AgentPermissionDecision.AllowOnce : AgentPermissionDecision.RejectOnce);
        };
        var session = Session(AgentProviderKind.Acp, "acp");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var result = await bridge.RunTurnAsync(Turn(session, "child permission") with
        {
            Attachments = [new("/note.txt", "Note", "text/plain", null, false)]
        }, _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        Assert.Multiple(() =>
        {
            Assert.That(ReadMockLog().Where(line => line.StartsWith("asked ", StringComparison.Ordinal)), Is.EqualTo(new[]
            {
                "asked helper call=allow", "asked helper call=deny", "asked helper look=allow",
                "asked stranger call=cancelled", "asked phantom call=cancelled"
            }));
            // The user is asked about the child's call, not the parent's call of the same ID that reads a file the user sent.
            // The child's own read of that file is allowed without asking, as the root's is.
            Assert.That(requests.Select(request => (request.ToolName, request.McpServerName, request.IsReadOnly)),
                Is.EqualTo(new (string, string?, bool)[] { ("mcp__beutl__edit", "beutl", false), ("mcp__beutl__edit", "beutl", false) }));
        });
    }

    [Test]
    public async Task CancellingAcpTurnCancelsAChildsPermission()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0;
        bridge.PermissionHandler = async (_, token) =>
        {
            Interlocked.Increment(ref asked);
            requested.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return AgentPermissionDecision.AllowOnce;
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
        };

        var session = Session(AgentProviderKind.Acp, "acp");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var turn = Turn(session, "child permission pending");
        var running = bridge.RunTurnAsync(turn, _timeout.Token);
        await Task.WhenAny(requested.Task, running).WaitAsync(_timeout.Token);
        Assert.That(requested.Task.IsCompleted, Is.True, "The child's request did not reach the user.");
        await bridge.CancelTurnAsync(turn.ThreadId, turn.TurnId, _timeout.Token);
        await cancelled.Task.WaitAsync(_timeout.Token);
        Assert.That((await running).Status, Is.EqualTo(AgentTurnStatus.Cancelled));
        // A request that comes after the turn was cancelled is not asked either.
        Assert.That(ReadMockLog(), Does.Contain("asked after cancel=cancelled"));
        Assert.That(asked, Is.EqualTo(1));
    }

    [Test]
    public async Task AcpChildStaysUnderTheFirstToolOfItsAnnouncerThatRefersToIt()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var session = Session(AgentProviderKind.Acp, "acp");
        await bridge.OpenSessionAsync(session, _timeout.Token);

        // A child is announced by the root session or by another child, whose tools start it, wait for it, send to it and close
        // it. Tools of other sessions refer to it too: a sibling's, and for a child of a child the root's. Each child gets these
        // and its announcement in every order.
        var steps = new List<object?[]> { new object?[] { null, Subagent("peer") }, new object?[] { null, Subagent("host") } };
        var cases = new List<(string Child, string? Announcer, string[] Order)>();
        foreach (var (announcer, kinds) in new (string?, string[])[]
                 {
                     (null, ["announce", "start", "wait", "send", "close", "sibling"]),
                     ("host", ["announce", "start", "wait", "close", "root", "sibling"]),
                     (null, ["announce", "sibling"]),
                     ("host", ["announce", "root", "sibling"])
                 })
        {
            foreach (string[] order in Permutations(kinds))
            {
                string child = $"child-{cases.Count}";
                cases.Add((child, announcer, order));
                foreach (string kind in order)
                {
                    string tool = $"{kind}-{child}";
                    object?[] step = kind switch
                    {
                        "announce" => [announcer, Subagent(child)],
                        "sibling" => ["peer", ToolCall(tool, child)],
                        "root" => [null, ToolCall(tool, child)],
                        // A wait can be for several children.
                        "wait" => [announcer, ToolCall(tool, child, "peer")],
                        _ => [announcer, ToolCall(tool, child)]
                    };
                    steps.Add(step);
                }
            }
        }

        var result = await bridge.RunTurnAsync(ScriptedTurn(session, steps), _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);

        var starts = timeline.OfType<AgentToolCallStarted>().ToArray();
        var ids = starts.DistinctBy(row => row.ToolName).ToDictionary(row => row.ToolName, row => row.ToolCallId);
        var rows = starts.ToLookup(row => row.ToolCallId, row => row.ParentToolCallId);
        var wrong = new List<string>();
        foreach (var (child, announcer, order) in cases)
        {
            string? enclosing = announcer is null ? null : "subagent:" + announcer;
            // Only a tool of the announcer's own session can have started it.
            string? first = order.FirstOrDefault(kind => kind is "start" or "wait" or "send" or "close");
            string?[] expected = first is null ? [enclosing]
                : Array.IndexOf(order, first) < Array.IndexOf(order, "announce") ? [ids[$"{first}-{child}"]]
                : [enclosing, ids[$"{first}-{child}"]];
            // Where the row sits, each time that changes.
            var actual = new List<string?>();
            foreach (string? parent in rows["subagent:" + child])
            {
                if (actual.Count == 0 || actual[^1] != parent)
                    actual.Add(parent);
            }
            if (!actual.SequenceEqual(expected))
                wrong.Add($"{announcer ?? "root"}: {string.Join(" ", order)} -> {string.Join(" ", actual.Select(id => id ?? "top"))}");
        }
        Assert.That(wrong, Is.Empty, $"{wrong.Count} of {cases.Count} orders");
    }

    [Test]
    public async Task AcpChildrenKeepTheirRowsAndLabelsAcrossTurns()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        int asked = 0;
        bridge.PermissionHandler = (_, _) =>
        {
            Interlocked.Increment(ref asked);
            return Task.FromResult(AgentPermissionDecision.AllowOnce);
        };
        var session = Session(AgentProviderKind.Acp, "acp");
        await bridge.OpenSessionAsync(session, _timeout.Token);

        // A child in the background goes on after the turn that started it, between turns and into the next one.
        var first = ScriptedTurn(session,
        [
            [null, Subagent("a", "running", "Render check", "Reviewer")],
            [null, ToolCall("spawn", "a")],
            [null, Says("Started it.", "root")],
            ["a", ToolCall("frames")],
            // A child of its own, which it tells of itself.
            ["a", Subagent("g", "running", "Frames")],
            ["$reply", null],
            ["a", Says("between turns ", "words")],
            ["$ask", "a"]
        ]);
        var second = ScriptedTurn(session,
        [
            ["a", new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "frames", ["status"] = "completed" }],
            ["a", Says("and after", "words")],
            ["a", Subagent("g", "idle")],
            [null, Subagent("a", "idle")]
        ]);
        // A later turn gives it more work.
        var third = ScriptedTurn(session,
        [
            [null, ToolCall("send", "a")],
            [null, Subagent("a", "running")],
            ["a", Subagent("g", "running")],
            ["a", Subagent("g", "idle")],
            ["a", Says("Second answer", "more")],
            [null, Subagent("a", "idle")]
        ]);
        foreach (var turn in new[] { first, second, third })
        {
            var result = await bridge.RunTurnAsync(turn, _timeout.Token);
            Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        }

        // A session that is loaded again replays the announcement, which brings the labels back and nothing else.
        await bridge.CloseSessionAsync(session.ThreadId, _timeout.Token);
        var reloaded = session with
        {
            ExternalSessionId = "acp-saved-session",
            Environment = new Dictionary<string, string>(session.Environment!) { ["BEUTL_MOCK_ACP_REPLAY_CHILD"] = "1" }
        };
        await bridge.OpenSessionAsync(reloaded, _timeout.Token);
        // It says something more without new work, which the current turn takes, and is then given more.
        var fourth = ScriptedTurn(reloaded, [["a", Says("trailing words", "late")]]);
        var fifth = ScriptedTurn(reloaded,
            [[null, ToolCall("resend", "a")], [null, Subagent("a", "running")], [null, Subagent("a", "idle")]]);
        foreach (var turn in new[] { fourth, fifth })
            Assert.That((await bridge.RunTurnAsync(turn, _timeout.Token)).Status, Is.EqualTo(AgentTurnStatus.Completed));

        const string a = "subagent:a";
        var rows = timeline.OfType<AgentToolCallStarted>().Where(row => row.ToolCallId == a).ToArray();
        // Its row stays in the turn that holds it until its work ends, and new work in a later turn gets a row in that one.
        Guid?[] turns = [first.TurnId, third.TurnId, fourth.TurnId, fifth.TurnId];
        Assert.Multiple(() =>
        {
            Assert.That(rows.Select(row => row.TurnId).Distinct(), Is.EqualTo(turns));
            Assert.That(rows.Select(row => (row.BackgroundTitle, row.Subagent?.Role)),
                Is.All.EqualTo(((string?)"Render check", (string?)"Reviewer")));
            Assert.That(rows.GroupBy(row => row.TurnId).Select(turn => turn.Last().ParentToolCallId),
                Is.EqualTo(new[] { "spawn", "send", null, "resend" }));
            Assert.That(timeline.OfType<AgentToolCallStarted>().Where(row => row.TurnId == second.TurnId), Is.Empty);
            // Every row ends, the one made for words that came after its work had ended too.
            Assert.That(timeline.OfType<AgentToolCallCompleted>().Where(row => row.ToolCallId == a)
                .Select(row => (row.TurnId, row.Status)),
                Is.EqualTo(turns.Select(turn => (turn, AgentToolStatus.Completed))));
            Assert.That(timeline.OfType<AgentAssistantMessageCompleted>().Select(row => (row.TurnId, row.ParentToolCallId, row.Text)),
                Is.EqualTo(new (Guid?, string?, string)[]
                {
                    (first.TurnId, null, "Started it."),
                    (first.TurnId, a, "between turns and after"),
                    (third.TurnId, a, "Second answer"),
                    (fourth.TurnId, a, "trailing words")
                }));
            Assert.That(timeline.OfType<AgentAssistantTextDelta>().Where(row => row.ParentToolCallId is not null)
                .Select(row => (row.TurnId, row.Text)), Is.EqualTo(new (Guid?, string)[]
                {
                    (first.TurnId, "between turns "), (first.TurnId, "and after"), (third.TurnId, "Second answer"),
                    (fourth.TurnId, "trailing words")
                }));
            // The child's own call ends in the turn that holds it too.
            var frames = timeline.OfType<AgentToolCallStarted>().Single(row => row.ToolName == "frames");
            Assert.That(frames.ParentToolCallId, Is.EqualTo(a));
            Assert.That(timeline.OfType<AgentToolCallCompleted>().Single(row => row.ToolCallId == frames.ToolCallId).TurnId,
                Is.EqualTo(first.TurnId));
            // A child of a child follows the row that it is under.
            Assert.That(timeline.OfType<AgentToolCallStarted>().Where(row => row.ToolCallId == "subagent:g")
                    .Select(row => (row.TurnId, row.ParentToolCallId, row.BackgroundTitle)),
                Is.EqualTo(new (Guid?, string?, string?)[] { (first.TurnId, a, "Frames"), (third.TurnId, a, "Frames") }));
            Assert.That(timeline.OfType<AgentToolCallCompleted>().Where(row => row.ToolCallId == "subagent:g")
                    .Select(row => row.TurnId),
                Is.EqualTo(new Guid?[] { first.TurnId, third.TurnId }));
            // No turn can ask the user between turns.
            Assert.That(ReadMockLog(), Does.Contain("asked a=cancelled"));
            Assert.That(asked, Is.Zero);
        });
    }

    [Test]
    public async Task AcpChildGivenMoreWorkSitsUnderTheCallThatGaveIt()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var session = Session(AgentProviderKind.Acp, "acp");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var first = ScriptedTurn(session, [[null, Subagent("a", "running")], [null, ToolCall("spawn", "a")]]);
        // It ends in the next turn, after the parent has waited for it, and is then given more work.
        var second = ScriptedTurn(session,
        [
            [null, ToolCall("wait", "a")], [null, Subagent("a", "idle")],
            [null, ToolCall("send", "a")], [null, Subagent("a", "running")]
        ]);
        foreach (var turn in new[] { first, second })
            Assert.That((await bridge.RunTurnAsync(turn, _timeout.Token)).Status, Is.EqualTo(AgentTurnStatus.Completed));

        Assert.That(timeline.OfType<AgentToolCallStarted>().Where(row => row.ToolCallId == "subagent:a")
                .Select(row => (row.TurnId, row.ParentToolCallId)),
            Is.EqualTo(new (Guid?, string?)[] { (first.TurnId, null), (first.TurnId, "spawn"), (second.TurnId, "send") }));
    }

    [Test]
    public async Task AcpPlansOfOtherSessionsLeaveTheThreadsPlansAlone()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var session = Session(AgentProviderKind.Acp, "acp");
        await bridge.OpenSessionAsync(session, _timeout.Token);

        // Every kind of plan from a child, a child of a child, a session that a call only refers to and a stranger, while they
        // work and after their work has ended. The named ones take the ID of the thread's own plan.
        static JsonArray Entries(string content) =>
            new(new JsonObject { ["content"] = content, ["priority"] = "medium", ["status"] = "pending" });
        static JsonObject Named(string type, string key, JsonNode value) => new()
        {
            ["sessionUpdate"] = "plan_update",
            ["plan"] = new JsonObject { ["type"] = type, ["planId"] = "shared", [key] = value }
        };
        static JsonObject Removal() => new() { ["sessionUpdate"] = "plan_removed", ["planId"] = "shared" };
        static IEnumerable<object?[]> Plans(string sender) =>
        [
            [sender, new JsonObject { ["sessionUpdate"] = "plan", ["entries"] = Entries(sender) }],
            [sender, Named("items", "entries", Entries(sender))],
            [sender, Named("markdown", "content", sender)],
            [sender, Removal()]
        ];
        var steps = new List<object?[]>
        {
            new object?[] { null, Subagent("a", "running") },
            new object?[] { null, ToolCall("spawn", "a") },
            new object?[] { null, ToolCall("look", "referred") },
            new object?[] { null, Named("items", "entries", Entries("Root step")) },
            new object?[] { "a", Subagent("g", "running") }
        };
        foreach (string sender in new[] { "a", "g", "referred", "stranger" })
            steps.AddRange(Plans(sender));
        steps.Add(["a", Subagent("g", "idle")]);
        steps.Add([null, Subagent("a", "idle")]);
        foreach (string sender in new[] { "a", "g" })
            steps.AddRange(Plans(sender));
        // The thread's own removal still arrives.
        steps.Add([null, Removal()]);

        var result = await bridge.RunTurnAsync(ScriptedTurn(session, steps), _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        Assert.Multiple(() =>
        {
            Assert.That(timeline.OfType<AgentToolCallStarted>().Select(row => row.ToolCallId),
                Does.Contain("subagent:a").And.Contain("subagent:g"));
            Assert.That(timeline.OfType<AgentPlanUpdated>().Select(plan => (plan.PlanId, plan.Markdown, plan.Steps.SingleOrDefault()?.Text)),
                Is.EqualTo(new (string?, string?, string?)[] { ("shared", null, "Root step") }));
            Assert.That(timeline.OfType<AgentPlanRemoved>().Select(plan => plan.PlanId), Is.EqualTo(new[] { "shared" }));
        });
    }

    // However a session ends, no row of a child or of its calls stays in progress on the screen, and none that had ended
    // changes, whatever was last told of it.
    [Test]
    public async Task AcpSessionEndsTheRowsOfChildrenStillInProgressAndNoOthers()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);

        // What a child tells of itself after it is announced, the last of which is what its rows are left in.
        (string Name, string?[] States)[] states =
        [
            ("running", ["running"]), ("requires_action", ["requires_action"]), ("unknown", ["unknown"]),
            ("null", ["running", null]), ("no state", []), ("unknown after idle", ["running", "end_turn", "unknown"]),
            ("completed", ["running", "end_turn"]), ("failed", ["running", "error"]), ("cancelled", ["running", "cancelled"])
        ];
        // A child with a call of every status and a message that it is still writing.
        static IEnumerable<object?[]> Work(string? announcer, string child, params string?[] states) =>
        [
            [announcer, Subagent(child, title: child)],
            .. new string?[] { null, "pending", "in_progress", "completed", "failed" }
                .Select(status => (object?[])[child, Call(status)]),
            .. states.Select(state => (object?[])[announcer, State(child, state)]),
            [child, Says("half " + child, child)]
        ];
        object?[][] first =
        [
            [null, Subagent("host", "running")],
            .. states.SelectMany(state => Work(null, state.Name, state.States)),
            .. states.SelectMany(state => Work("host", "nested " + state.Name, state.States)),
            // Given more work in the next turn, these leave rows behind in this one.
            .. Work(null, "moved", "running", "end_turn", "unknown"),
            .. Work(null, "resumed", "running", "end_turn")
        ];
        object?[][] second = [[null, State("moved", "running")], [null, State("resumed", "running")], ["moved", Says("more", "more")]];
        // A turn that fails, or that the agent cancels, ends its rows itself.
        object?[][] third = [.. Work(null, "failing", "running"), ["$fail", null]];
        object?[][] fourth = [.. Work(null, "cancelling", "running"), ["$reply", "cancelled"]];

        var wrong = new List<string>();
        foreach (string way in new[] { "closed", "stopped", "gone in a turn", "gone between turns", "gone, its output held open" })
        {
            var session = Session(AgentProviderKind.Acp, "acp");
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.TimelineEventReceived += entry =>
            {
                if (entry is AgentSessionStateChanged { State: AgentSessionState.Closed } && entry.ThreadId == session.ThreadId)
                    closed.TrySetResult();
            };
            await bridge.OpenSessionAsync(session, _timeout.Token);
            var turns = new List<AgentTurnRequest>();
            Task<AgentTurnSummary> Run(object?[][] steps)
            {
                turns.Add(ScriptedTurn(session, steps));
                return bridge.RunTurnAsync(turns[^1], _timeout.Token);
            }
            AgentTimelineEvent[] Events() => [.. timeline.Where(entry => entry.ThreadId == session.ThreadId)];

            var statuses = new List<AgentTurnStatus>();
            foreach (var steps in new[] { first, second, third, fourth })
                statuses.Add((await Run(steps)).Status);
            Assert.That(statuses, Is.EqualTo(new[]
                { AgentTurnStatus.Completed, AgentTurnStatus.Completed, AgentTurnStatus.Failed, AgentTurnStatus.Cancelled }));

            // The last turn is the one that is stopped or that the agent goes in, unless the session ends between turns.
            string gone = $"gone-{session.ThreadId:N}";
            object?[][] last = [.. Work(null, "last", "running")];
            Task<AgentTurnSummary>? running = null;
            if (way == "gone between turns")
                await Run([.. last, ["$exit", gone]]);
            else if (way != "closed")
            {
                var ready = WaitForDelta(bridge, "ready");
                object?[][] exit = way switch { "gone in a turn" => [["$exit", gone]], "stopped" => [], _ => [["$leave", gone]] };
                running = Run([.. last, .. exit, [null, Says("ready", "ready")], ["$hold", null]]);
                await ready.WaitAsync(_timeout.Token);
            }

            // What the screen shows before the session starts to end.
            int ending = Events().Length;
            if (way == "closed")
                await bridge.CloseSessionAsync(session.ThreadId, _timeout.Token);
            else if (way == "stopped")
                await bridge.CancelTurnAsync(session.ThreadId, turns[^1].TurnId, _timeout.Token);
            else
                File.WriteAllText(Path.Combine(_directory.FullName, gone), "");
            if (running is not null)
                await running;
            await closed.Task.WaitAsync(_timeout.Token);
            if (way == "gone, its output held open")
            {
                using var keeper = ReadProcess("keeper");
                File.WriteAllText(Path.Combine(_directory.FullName, "keeper-stop"), "");
                await keeper.WaitForExitAsync(_timeout.Token);
            }

            var events = Events();
            int closedAt = Array.FindIndex(events, entry => entry is AgentSessionStateChanged { State: AgentSessionState.Closed });
            var before = Screen(events[..ending]);
            Assert.That(before.Keys.Select(row => row.Id), Is.SupersetOf(states.SelectMany(state =>
                new[] { "subagent:" + state.Name, "subagent:nested " + state.Name })));
            foreach (var (row, status) in Screen(events))
            {
                var ends = Enumerable.Range(ending, events.Length - ending).Where(index => events[index] switch
                {
                    AgentToolCallUpdated update => (update.TurnId, update.ToolCallId) == row,
                    AgentToolCallCompleted completion => (completion.TurnId, completion.ToolCallId) == row,
                    _ => false
                }).ToArray();
                bool ended = before.TryGetValue(row, out var was) && was is not (AgentToolStatus.Running or AgentToolStatus.Pending);
                // One still in progress is cancelled once, before the failure of its turn would end it as failed, and before
                // the session says that it is closed.
                int failedAt = Array.FindIndex(events, ending, entry => entry is AgentTurnFailed && entry.TurnId == row.Turn);
                bool right = ended ? status == was && ends.Length == 0
                    : status == AgentToolStatus.Cancelled && ends.Length <= 1
                        && ends.All(index => index < closedAt && (failedAt < 0 || index < failedAt));
                if (!right)
                {
                    wrong.Add($"{way}: turn {turns.FindIndex(turn => turn.TurnId == row.Turn) + 1}, {row.Id}: "
                        + $"{was} became {status} with {ends.Length} more");
                }
            }

            // Every word of a child is in a completed message of its turn before the session says that it is closed.
            var written = events.OfType<AgentAssistantTextDelta>().Where(delta => delta.ParentToolCallId is not null)
                .ToLookup(delta => (delta.TurnId, delta.ParentToolCallId), delta => delta.Text);
            var completed = events[..closedAt].OfType<AgentAssistantMessageCompleted>()
                .ToLookup(message => (message.TurnId, message.ParentToolCallId), message => message.Text);
            wrong.AddRange(written.Where(said => string.Concat(said) != string.Concat(completed[said.Key]))
                .Select(said => $"{way}: {said.Key.ParentToolCallId} lost text"));
        }

        Assert.That(wrong, Is.Empty, string.Join(Environment.NewLine, wrong.Take(40)));

        static JsonObject State(string child, string? state)
        {
            var update = Subagent(child);
            update["state"] = state switch
            {
                null => null,
                "end_turn" or "error" or "cancelled" => new JsonObject { ["state"] = "idle", ["stopReason"] = state },
                _ => new JsonObject { ["state"] = state }
            };
            return update;
        }

        static JsonObject Call(string? status)
        {
            var call = ToolCall(status ?? "no status");
            if (status is not null)
                call["status"] = status;
            return call;
        }

        // What the screen shows of each row, as AgentThreadTimeline does: a turn that fails or is cancelled ends its rows.
        static Dictionary<(Guid? Turn, string Id), AgentToolStatus> Screen(IEnumerable<AgentTimelineEvent> events)
        {
            var rows = new Dictionary<(Guid? Turn, string Id), AgentToolStatus>();
            foreach (var entry in events)
            {
                switch (entry)
                {
                    case AgentToolCallStarted row:
                        rows.TryAdd((row.TurnId, row.ToolCallId), AgentToolStatus.Running);
                        break;
                    case AgentToolCallUpdated row:
                        rows[(row.TurnId, row.ToolCallId)] = row.Status;
                        break;
                    case AgentToolCallCompleted row:
                        rows[(row.TurnId, row.ToolCallId)] = row.Status;
                        break;
                    case AgentTurnFailed or AgentTurnCancelled:
                        foreach (var key in rows.Where(row => row.Key.Turn == entry.TurnId
                                     && row.Value is AgentToolStatus.Running or AgentToolStatus.Pending).Select(row => row.Key).ToArray())
                            rows[key] = entry is AgentTurnFailed ? AgentToolStatus.Failed : AgentToolStatus.Cancelled;
                        break;
                }
            }
            return rows;
        }
    }

    [Test]
    public async Task AcpPreservesToolMetadataAndPublishesCommandUpdates()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var session = Session(AgentProviderKind.Acp, "acp");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var result = await bridge.RunTurnAsync(Turn(session, "metadata"), _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        Assert.Multiple(() =>
        {
            var command = timeline.OfType<AgentToolCallStarted>().Single(item => item.IsBackground);
            Assert.That(command.BackgroundTitle, Is.EqualTo("render-preview"));
            Assert.That(command.ParentToolCallId, Is.EqualTo("coordinator"));
            Assert.That(timeline.OfType<AgentToolCallCompleted>().Single().ParentToolCallId, Is.EqualTo("coordinator"));
            Assert.That(timeline.OfType<AgentComposerSuggestionsChanged>().Select(item => item.Suggestions.Single().Name),
                Is.EqualTo(new[] { "build-plan", "render" }));
        });
    }

    [Test]
    public async Task CodexAndClaudeDiscoverModelsWithoutSendingAPrompt()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var codex = await bridge.ListModelsAsync(DiscoveryRequest(AgentProviderKind.Codex, "codex"), _timeout.Token);
        var claude = await bridge.ListModelsAsync(DiscoveryRequest(AgentProviderKind.ClaudeCode, "claude"), _timeout.Token);

        Assert.That(codex.Select(model => model.Id), Is.EqualTo(new[] { "gpt-6.2-sol", "gpt-6.2-astra" }));
        Assert.That(codex[0].ShortName, Is.EqualTo("6.2 Sol"));
        Assert.That(codex[0].DefaultReasoningEffort, Is.EqualTo("low"));
        Assert.That(codex[0].ReasoningEfforts, Is.EqualTo(new[] { "low", "max" }));
        Assert.That(codex[0].IsProviderDefault, Is.True);
        Assert.That(claude.Single().ResolvedModelId, Is.EqualTo("claude-opus-test"));
        Assert.That(claude[0].DisplayName, Is.EqualTo("Claude Opus Test"));
        Assert.That(claude[0].ReasoningEfforts, Is.EqualTo(new[] { "low", "high" }));
        Assert.That(ReadMockLog(), Does.Not.Contain("thread/start").And.Not.Contain("claude prompt"));
    }

    [TestCase("supported", 1, 0)]
    [TestCase("unsupported", 0, 1)]
    [TestCase("method-not-found", 1, 1)]
    [TestCase("empty", 1, 1)]
    [TestCase("omitted", 1, 1)]
    [TestCase("null", 1, 1)]
    [TestCase("empty-model-options", 1, 1)]
    [TestCase("empty-model-groups", 1, 1)]
    [TestCase("empty-first-model", 1, 1)]
    [TestCase("effort", 1, 1)]
    [TestCase("legacy", 1, 1)]
    public async Task AcpColdModelDiscovery(string preview, int previews, int sessions)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var request = DiscoveryRequest(AgentProviderKind.Acp, "acp");
        var models = await bridge.ListModelsAsync(request with
        {
            Environment = new Dictionary<string, string>(request.Environment!) { ["BEUTL_MOCK_ACP_PREVIEW"] = preview }
        }, _timeout.Token);
        var log = ReadMockLog();
        Assert.Multiple(() =>
        {
            Assert.That(log.Count(line => line == "acp initialize"), Is.EqualTo(1));
            Assert.That(log.Count(line => line == "session/options"), Is.EqualTo(previews));
            Assert.That(log.Count(line => line == "session/new"), Is.EqualTo(sessions));
            Assert.That(log.Count(line => line == "session/load"), Is.Zero);
            Assert.That(log.Count(line => line == "session/close"), Is.EqualTo(sessions));
        });
        if (preview == "legacy")
        {
            Assert.That(models.Select(m => (m.Id, m.DisplayName, m.IsProviderDefault)),
                Is.EqualTo(new[] { ("first", "First", false), ("second", "Second", true) }));
            Assert.That(models.All(m => m.ReasoningEfforts.Count == 0 && m.DefaultReasoningEffort == null), Is.True);
            return;
        }

        Assert.That(models.Select(m => m.Id), Is.EqualTo(new[] { "draft", "cinema" }));
        Assert.That(models.Select(m => m.IsProviderDefault), Is.EqualTo(new[] { true, false }));
        Assert.That(models.Select(m => m.IsSecondary), Is.All.False);
        foreach (var model in models)
            Assert.That(model.ReasoningEfforts, Is.EqualTo(new[] { "fast", "deep" }));
        Assert.That(models[0].DefaultReasoningEffort, Is.EqualTo("fast"));
        Assert.That(models[1].DefaultReasoningEffort, Is.Null);
    }

    [Test]
    public async Task AcpColdModelDiscoveryFailsWhenPreviewDisconnects()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var request = DiscoveryRequest(AgentProviderKind.Acp, "acp");
        await Assert.ThatAsync(async () => await bridge.ListModelsAsync(request with
        {
            Environment = new Dictionary<string, string>(request.Environment!) { ["BEUTL_MOCK_ACP_PREVIEW"] = "disconnect" }
        }, _timeout.Token), Throws.TypeOf<AgentRpcException>());

        var log = ReadMockLog();
        Assert.Multiple(() =>
        {
            Assert.That(log.Count(line => line == "acp initialize"), Is.EqualTo(1));
            Assert.That(log.Count(line => line == "session/options"), Is.EqualTo(1));
            Assert.That(log.Count(line => line == "session/new"), Is.Zero);
        });
    }

    [Test]
    public async Task AcpPreviewLeavesSessionResumeReuseAndCommandDiscoveryIntact()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var ct = _timeout.Token;
        var request = DiscoveryRequest(AgentProviderKind.Acp, "acp");
        request = request with
        {
            Environment = new Dictionary<string, string>(request.Environment!) { ["BEUTL_MOCK_ACP_PREVIEW"] = "supported" }
        };
        var cold = await bridge.ListModelsAsync(request, ct);
        var session = Session(AgentProviderKind.Acp, "acp") with
        {
            Environment = new Dictionary<string, string> { ["BEUTL_MOCK_ACP_PREVIEW"] = "supported" }
        };
        var opened = await bridge.OpenSessionAsync(session, ct);
        Assert.That(opened.ExternalSessionId, Is.EqualTo("acp-saved-session"));
        var live = await bridge.ListModelsAsync(request with { ThreadId = session.ThreadId }, ct);
        Assert.That(live.Select(m => m.Id), Is.EqualTo(cold.Select(m => m.Id)));
        await bridge.CloseSessionAsync(session.ThreadId, ct);
        await bridge.OpenSessionAsync(session with { ExternalSessionId = opened.ExternalSessionId }, ct);
        var suggestions = await bridge.ListComposerSuggestionsAsync(
            SuggestionRequest(AgentProviderKind.Acp, "acp") with { Environment = request.Environment }, ct);
        Assert.That(suggestions.Single().Name, Is.EqualTo("build-plan"));
        var log = ReadMockLog();
        Assert.That(log.Count(line => line == "session/options"), Is.EqualTo(1));
        Assert.That(log.Count(line => line == "session/new"), Is.EqualTo(2));
        Assert.That(log.Count(line => line == "session/load"), Is.EqualTo(1));
    }

    [Test]
    public async Task AcpDiscoversGroupedOptionsAndAppliesModelAndEffortOnTheExistingSession()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var models = await bridge.ListModelsAsync(DiscoveryRequest(AgentProviderKind.Acp, "acp"), _timeout.Token);
        Assert.That(models.Select(model => model.Id), Is.EqualTo(new[] { "draft", "cinema" }));
        Assert.That(models[0].IsProviderDefault, Is.True);
        Assert.That(models[1].ReasoningEfforts, Is.EqualTo(new[] { "fast", "deep" }));

        var session = Session(AgentProviderKind.Acp, "acp") with { Model = "cinema", ReasoningEffort = "deep" };
        var opened = await bridge.OpenSessionAsync(session, _timeout.Token);
        await bridge.OpenSessionAsync(session with { ExternalSessionId = opened.ExternalSessionId, ReasoningEffort = "fast" }, _timeout.Token);
        var log = ReadMockLog();
        Assert.That(log, Does.Contain("model-id=cinema").And.Contain("effort-id=deep").And.Contain("effort-id=fast"));
        Assert.That(log.Count(line => line == "session/new"), Is.EqualTo(2));
        Assert.That(log, Does.Not.Contain("session/load"));
    }

    [Test]
    public async Task CrashFailsActiveTurnReapsDescendantsAndNextPingRestarts()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var health = await bridge.PingAsync(_timeout.Token);
        using var process = Process.GetProcessById(health.ProcessId);
        var session = Session(AgentProviderKind.Acp, "acp");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var waiting = WaitForDelta(bridge, "waiting");
        var running = bridge.RunTurnAsync(Turn(session, "crash"), _timeout.Token);
        await waiting.WaitAsync(_timeout.Token);
        using var provider = ReadProcess("provider");
        using var descendant = ReadProcess("descendant");

        process.Kill();
        await Assert.ThatAsync(async () => await running, Throws.TypeOf<AgentWorkerDisconnectedException>());
        await Task.WhenAll(provider.WaitForExitAsync(_timeout.Token), descendant.WaitForExitAsync(_timeout.Token));
        Assert.That((await bridge.PingAsync(_timeout.Token)).ProcessId, Is.Not.EqualTo(health.ProcessId));
    }

    [TestCase(AgentProviderKind.Acp, "acp")]
    [TestCase(AgentProviderKind.Codex, "codex")]
    [TestCase(AgentProviderKind.ClaudeCode, "claude")]
    public async Task FormatsMentionsAttachmentsAndLinkHintsForTheProvider(AgentProviderKind provider, string mockMode)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var session = Session(provider, mockMode);
        await bridge.OpenSessionAsync(session, _timeout.Token);
        string project = Path.Combine(_directory.FullName, "demo.bproj");
        string clip = Path.Combine(_directory.FullName, "media", "clip.mp4");
        string pastedText = Path.Combine(_directory.FullName, "pasted-text.txt");
        string sceneId = Guid.NewGuid().ToString("D");
        string elementId = Guid.NewGuid().ToString("D");
        string objectId = Guid.NewGuid().ToString("D");
        var mentions = new AgentContextMention[]
        {
            new(AgentContextMentionKind.Scene, "Opening", sceneId, Detail: "1920 × 1080 · 24 fps · 6 s", Token: "@Opening"),
            new(AgentContextMentionKind.Element, "Title", elementId,
                Detail: "0.5–2.25 s · Layer 2", Token: "@Title", SceneId: sceneId, StartSeconds: 0.5, EndSeconds: 2.25),
            new(AgentContextMentionKind.File, "clip.mp4", Path: clip, Detail: "media/clip.mp4", Token: "@clip.mp4"),
            new(AgentContextMentionKind.Object, "Title text", objectId, Token: "@Title-text", SceneId: sceneId,
                ElementId: elementId, TypeName: "Beutl.Graphics.Shapes.TextBlock")
        };
        var context = new AgentContextSnapshot("instance", project, "Demo", null, null, null, null, null, null, null,
            [], [new(pastedText, "text/plain")], mentions);
        var request = Turn(session, "Review @Opening @Title @clip.mp4 @Title-text") with { Context = context };
        var result = await bridge.RunTurnAsync(request, _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);

        const string prefix = "mention-prompt=";
        string line = ReadMockLog().Single(entry => entry.StartsWith(prefix, StringComparison.Ordinal));
        string prompt = JsonSerializer.Deserialize<string>(line[prefix.Length..])!;
        using var payload = JsonDocument.Parse(prompt[(prompt.LastIndexOf('\n') + 1)..]);
        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("[Beutl project context]").And.Contain("Resolve @tokens using mentions")
                .And.Contain("Read the text/plain files in attachedFiles").And.Contain("For kind: \"object\"")
                .And.Contain("targetId is the object ID, elementId is its owning element")
                .And.Contain("beutl://time/<seconds>").And.Contain("beutl://element/<elementId>")
                .And.Contain("beutl://object/<objectId>").And.Contain("beutl://scene/<sceneId>")
                .And.Contain("project-relative Markdown links"));
            Assert.That(AgentJson.Read<AgentContextSnapshot>(payload.RootElement).Mentions, Is.EqualTo(mentions));
            Assert.That(payload.RootElement.GetProperty("mentions")[1].GetProperty("kind").GetString(), Is.EqualTo("element"));
            Assert.That(payload.RootElement.GetProperty("mentions")[3].GetProperty("kind").GetString(), Is.EqualTo("object"));
            Assert.That(payload.RootElement.GetProperty("attachedFiles")[0].GetProperty("path").GetString(), Is.EqualTo(pastedText));
        });
    }

    [TestCase(AgentProviderKind.Codex, "codex")]
    [TestCase(AgentProviderKind.ClaudeCode, "claude")]
    public async Task ReviewNotesAreNumberedInThePromptAndStayWithTheMessage(AgentProviderKind kind, string mockMode)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var session = Session(kind, mockMode);
        await bridge.OpenSessionAsync(session, _timeout.Token);
        AgentReviewNote[] notes =
        [
            new(Guid.NewGuid(), 2.4, "Too close to the edge", SceneId: "scene", SceneName: "Opening",
                Region: new(20, 30, 260, 40, [20, 30, 280, 70]), Elements: [new("title", "Title"), new("backdrop", "Backdrop", IsBehind: true)], ImagePath: "/frame.jpg"),
            new(Guid.NewGuid(), 4, EndSeconds: 6.5, SceneId: "scene", SceneName: "Opening")
        ];
        var result = await bridge.RunTurnAsync(Turn(session, "phase4 handoff notes") with { Notes = notes }, _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);

        const string prefix = "handoff=";
        string prompt = JsonSerializer.Deserialize<string>(
            ReadMockLog().Single(line => line.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..])!;
        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.StartWith("phase4 handoff notes\n\n[Review notes]\n"));
            Assert.That(prompt[(prompt.LastIndexOf('\n') + 1)..], Is.EqualTo("""
                [{"number":1,"note":"Too close to the edge","time":2.4,"sceneId":"scene","scene":"Opening","region":{"x":20,"y":30,"width":260,"height":40},"elements":[{"id":"title","name":"Title"},{"id":"backdrop","name":"Backdrop","isBehind":true}],"image":"/frame.jpg"},{"number":2,"from":4,"to":6.5,"sceneId":"scene","scene":"Opening"}]
                """));
            Assert.That(AgentJson.ToElement(timeline.OfType<AgentUserMessage>().Single().Notes).GetRawText(), Is.EqualTo(AgentJson.ToElement(notes).GetRawText()));
        });
    }

    [TestCase(AgentProviderKind.ClaudeCode, "claude")]
    [TestCase(AgentProviderKind.Acp, "acp")]
    public async Task AnAgentReadsTheFilesSentAlongWithoutAsking(AgentProviderKind kind, string mockMode)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var asked = new List<string>();
        bridge.PermissionHandler = (request, _) =>
        {
            asked.Add(request.ToolName);
            return Task.FromResult(AgentPermissionDecision.RejectOnce);
        };
        var session = Session(kind, mockMode);
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var result = await bridge.RunTurnAsync(Turn(session, "open /note.jpg /reference.png /secret.txt") with
        {
            Attachments = [new("/reference.png", "Reference", "image/png", null, true)],
            Notes = [new(Guid.NewGuid(), 1, ImagePath: "/note.jpg"), new(Guid.NewGuid(), 2)]
        }, _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        string[] reads = [.. ReadMockLog().Where(line => line.StartsWith("read ", StringComparison.Ordinal))];
        Assert.Multiple(() =>
        {
            Assert.That(reads, Is.EqualTo(new[] { "read /note.jpg=allow", "read /reference.png=allow", "read /secret.txt=deny" }));
            Assert.That(asked, Is.EqualTo(new[] { "Read" }));
        });
    }

    private AgentSessionOpenRequest Session(AgentProviderKind provider, string mockMode)
    {
        string node = AgentBinaryLocator.Resolve("node", Environment.GetEnvironmentVariable("PATH"))
            ?? throw new InvalidOperationException("The mock agent requires Node.js on PATH.");
        string fixture = Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "MockAgent.mjs");
        return new AgentSessionOpenRequest(
            Guid.NewGuid(), provider, node, _directory.FullName, AgentPermissionMode.Supervised,
            [new StdioMcpServerSpec("beutl", "tool-host", ["--stdio"], new Dictionary<string, string> { ["PROFILE"] = "test" })],
            [fixture, mockMode], new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = Path.Combine(_directory.FullName, "claude-config") });
    }

    private static AgentTurnRequest Turn(AgentSessionOpenRequest session, string text) => new(session.ThreadId, Guid.NewGuid(), text);

    // The ACP mock agent plays the steps in order: each is a session, null for the root one, and what it sends. "$reply" ends
    // the turn there, and "$ask" has a session ask for permission.
    private AgentTurnRequest ScriptedTurn(AgentSessionOpenRequest session, IEnumerable<object?[]> steps)
    {
        string script = $"script-{Guid.NewGuid():N}.json";
        File.WriteAllText(Path.Combine(_directory.FullName, script), JsonSerializer.Serialize(steps));
        return Turn(session, "script " + script);
    }

    private static JsonObject Subagent(string child, string? state = null, string? title = null, string? description = null)
    {
        var update = new JsonObject { ["sessionUpdate"] = "subagent_update", ["sessionId"] = child };
        if (state is not null)
            update["state"] = new JsonObject { ["state"] = state };
        if (title is not null)
            update["title"] = title;
        if (description is not null)
            update["description"] = description;
        return update;
    }

    private static JsonObject ToolCall(string toolCallId, params string[] children) => new()
    {
        ["sessionUpdate"] = "tool_call",
        ["toolCallId"] = toolCallId,
        ["title"] = toolCallId,
        ["content"] = new JsonArray(
            [.. children.Select(child => (JsonNode)new JsonObject { ["type"] = "session", ["sessionId"] = child })])
    };

    private static JsonObject Says(string text, string messageId) => new()
    {
        ["sessionUpdate"] = "agent_message_chunk",
        ["messageId"] = messageId,
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text }
    };

    private static IEnumerable<string[]> Permutations(string[] items)
        => items.Length < 2 ? [items]
            : items.SelectMany(first => Permutations([.. items.Where(item => item != first)])
                .Select(rest => (string[])[first, .. rest]));

    private AgentModelListRequest DiscoveryRequest(AgentProviderKind kind, string mockMode)
    {
        var session = Session(kind, mockMode);
        return new AgentModelListRequest(mockMode, kind, session.ExecutablePath, session.WorkingDirectory, session.Arguments,
            new Dictionary<string, string>(session.Environment!) { ["BEUTL_MOCK_MODEL_DISCOVERY"] = "1" });
    }

    private AgentComposerSuggestionRequest SuggestionRequest(AgentProviderKind kind, string mockMode)
    {
        var request = DiscoveryRequest(kind, mockMode);
        return new AgentComposerSuggestionRequest(kind, request.ExecutablePath, request.WorkingDirectory, request.Arguments, request.Environment);
    }

    private static readonly AgentTurnCallbacks s_callbacks = new(_ => { },
        (_, _) => Task.FromResult(AgentPermissionDecision.RejectOnce),
        (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));

    private static Task<AgentTurnSummary> RunTurnAsync(AgentRuntimeManager runtime, string project, Guid threadId,
        AgentProviderDescriptor provider, string text, IReadOnlyList<McpServerSpec> mcpServers, CancellationToken cancellationToken)
        => runtime.RunTurnAsync(project, provider, new AgentTurnRequest(threadId, Guid.NewGuid(), text), mcpServers, s_callbacks,
            cancellationToken);

    private static ConcurrentQueue<AgentTimelineEvent> Capture(IAgentRuntimeBridge bridge)
    {
        var entries = new ConcurrentQueue<AgentTimelineEvent>();
        bridge.TimelineEventReceived += entries.Enqueue;
        return entries;
    }

    private static Task WaitForWork(IAgentRuntimeBridge bridge, Func<AgentBackgroundWorkChanged, bool> matches)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.TimelineEventReceived += entry =>
        {
            if (entry is AgentBackgroundWorkChanged work && matches(work))
                completion.TrySetResult();
        };
        return completion.Task;
    }

    private static Task WaitForDelta(IAgentRuntimeBridge bridge, string text)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.TimelineEventReceived += OnEvent;
        return completion.Task;

        void OnEvent(AgentTimelineEvent entry)
        {
            if (entry is AgentAssistantTextDelta delta && delta.Text == text)
            {
                bridge.TimelineEventReceived -= OnEvent;
                completion.TrySetResult();
            }
        }
    }

    private string[] ReadMockLog() => File.ReadAllLines(Path.Combine(_directory.FullName, "mock-agent.log"));

    private Process ReadProcess(string name)
    {
        string entry = ReadMockLog().Single(line => line.StartsWith(name + "=", StringComparison.Ordinal));
        return Process.GetProcessById(int.Parse(entry.AsSpan(name.Length + 1)));
    }

    private sealed class WorkerDiagnostics : ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Enqueue(formatter(state, exception));
    }
}
