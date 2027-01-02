using System.Collections.Concurrent;
using System.Globalization;
using Beutl.Agents;
using Beutl.RuntimeComponents;

namespace Beutl.Agents.Tests;

public sealed class AgentRuntimeManagerTests
{
    [TestCase("failed-open", AgentAuthState.Authenticated)]
    [TestCase("dispose", AgentAuthState.Unauthenticated)]
    [TestCase("delete", AgentAuthState.Unauthenticated)]
    [TestCase("switch", AgentAuthState.Unauthenticated)]
    public async Task AuthStatusEndsWithTheSession(string disconnect, AgentAuthState reported)
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-auth-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = new AgentProviderDescriptor("acp", AgentProviderKind.Acp, "ACP", Environment.ProcessPath!);
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await runtime.CreateThreadAsync(project, provider, "Opening", AgentPermissionMode.FullAccess);
            var changes = new ConcurrentQueue<AgentAuthState>();
            runtime.AuthStatusChanged += id => changes.Enqueue(runtime.GetAuthState(id));
            bridge.OnOpen = request =>
            {
                bridge.Emit(new AgentAuthStatusChanged(request.ThreadId, null, DateTimeOffset.UtcNow, reported));
                if (disconnect == "failed-open")
                    throw new InvalidOperationException("Session creation failed.");
                return null;
            };

            var run = RunTurnAsync(runtime, project, thread.Id, provider, "Test", []);
            if (disconnect == "failed-open")
                await Assert.ThatAsync(async () => await run, Throws.TypeOf<InvalidOperationException>());
            else
                await run;
            switch (disconnect)
            {
                case "dispose":
                    await runtime.DisposeAsync();
                    break;
                case "delete":
                    await runtime.DeleteThreadAsync(project, thread.Id);
                    break;
                case "switch":
                    await runtime.SetProviderAsync(project, thread.Id, "other", null, null);
                    break;
            }
            Assert.That(runtime.GetAuthState(provider.Id), Is.EqualTo(AgentAuthState.Unknown));
            Assert.That(changes, Is.EqualTo(new[] { reported, AgentAuthState.Unknown }));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // An agent that is signed out starts no session, so what it said stays after the open that failed. A new open is a case of
    // TheSignInStateAfterAnOpenDependsOnThatOpenAlone.
    [TestCase("nothing", AgentAuthState.Unauthenticated)]
    [TestCase("close", AgentAuthState.Unauthenticated)]
    [TestCase("clear-context", AgentAuthState.Unauthenticated)]
    [TestCase("sign-in-elsewhere", AgentAuthState.Authenticated)]
    [TestCase("delete", AgentAuthState.Unknown)]
    [TestCase("switch", AgentAuthState.Unknown)]
    [TestCase("connection-lost", AgentAuthState.Unknown)]
    [TestCase("dispose", AgentAuthState.Unknown)]
    public async Task AFailedOpenKeepsASignOutUntilSomethingReplacesIt(string then, AgentAuthState expected)
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-auth-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = new AgentProviderDescriptor("acp", AgentProviderKind.Acp, "ACP", Environment.ProcessPath!);
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await runtime.CreateThreadAsync(project, provider, "Opening", AgentPermissionMode.FullAccess);
            var changes = new ConcurrentQueue<AgentAuthState>();
            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            runtime.AuthStatusChanged += id =>
            {
                changes.Enqueue(runtime.GetAuthState(id));
                if (runtime.GetAuthState(id) == AgentAuthState.Unknown)
                    lost.TrySetResult();
            };
            // The thread has had a session, which leaves something to close.
            await RunTurnAsync(runtime, project, thread.Id, provider, "First", []);
            bridge.OnOpen = request =>
            {
                bridge.Emit(new AgentAuthStatusChanged(request.ThreadId, null, DateTimeOffset.UtcNow, AgentAuthState.Unauthenticated));
                throw new InvalidOperationException("Authentication required");
            };
            await Assert.ThatAsync(async () => await RunTurnAsync(runtime, project, thread.Id, provider, "Second", []),
                Throws.TypeOf<InvalidOperationException>());
            Assert.That(runtime.GetAuthState(provider.Id), Is.EqualTo(AgentAuthState.Unauthenticated));

            switch (then)
            {
                case "close":
                    await runtime.CloseSessionsAsync(project);
                    break;
                case "clear-context":
                    await runtime.ClearContextAsync(project, thread.Id);
                    break;
                case "sign-in-elsewhere":
                    bridge.OnOpen = request =>
                    {
                        bridge.Emit(new AgentAuthStatusChanged(request.ThreadId, null, DateTimeOffset.UtcNow, AgentAuthState.Authenticated));
                        return null;
                    };
                    var other = await runtime.CreateThreadAsync(project, provider, "Other", AgentPermissionMode.FullAccess);
                    await RunTurnAsync(runtime, project, other.Id, provider, "Signed in", []);
                    break;
                case "delete":
                    await runtime.DeleteThreadAsync(project, thread.Id);
                    break;
                case "switch":
                    await runtime.SetProviderAsync(project, thread.Id, "other", null, null);
                    break;
                case "connection-lost":
                    bridge.LoseConnection();
                    await lost.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    break;
                case "dispose":
                    await runtime.DisposeAsync();
                    break;
            }
            Assert.That(runtime.GetAuthState(provider.Id), Is.EqualTo(expected));
            Assert.That(changes, Is.EqualTo(expected == AgentAuthState.Unauthenticated
                ? [AgentAuthState.Unauthenticated] : new[] { AgentAuthState.Unauthenticated, expected }));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // Every open of a new process has the whole say: what its agent reported, and whether the session could be opened.
    [Test]
    public async Task TheSignInStateAfterAnOpenDependsOnThatOpenAlone()
    {
        AgentAuthState?[] reports = [null, AgentAuthState.Unknown, AgentAuthState.Authenticated,
            AgentAuthState.Unauthenticated, AgentAuthState.NotRequired];
        (AgentAuthState? Report, bool Opened)[] opens =
            [.. reports.SelectMany(report => new[] { (report, true), (report, false) })];
        var directory = Directory.CreateTempSubdirectory("beutl-agent-auth-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            string project = Path.Combine(directory.FullName, "project.beutl");
            // A thread begins with each open and goes on to others, and the k-th step goes k places further in the list. So
            // every open follows every other one, and itself, and each of them is also the first that a thread has.
            for (int start = 0; start < opens.Length; start++)
            {
                // Its own provider, so that no other thread has a say in what this one shows.
                var provider = new AgentProviderDescriptor($"acp-{start}", AgentProviderKind.Acp, "ACP", Environment.ProcessPath!);
                var thread = await runtime.CreateThreadAsync(project, provider, "Opening", AgentPermissionMode.FullAccess);
                bool live = false;
                int next = start;
                string before = "nothing";
                for (int step = 0; step <= opens.Length; step++)
                {
                    var (report, opened) = opens[next];
                    bridge.OnOpen = request =>
                    {
                        // As the worker does, a session that gives way closes before the next one starts.
                        if (live)
                        {
                            bridge.Emit(new AgentSessionStateChanged(
                                request.ThreadId, null, DateTimeOffset.UtcNow, AgentSessionState.Closed));
                        }
                        if (report is { } state)
                            bridge.Emit(new AgentAuthStatusChanged(request.ThreadId, null, DateTimeOffset.UtcNow, state));
                        live = opened;
                        return opened ? new AgentSessionInfo(request.ExternalSessionId, IsNewSession: true)
                            : throw new InvalidOperationException("Session creation failed.");
                    };
                    var run = RunTurnAsync(runtime, project, thread.Id, provider, "Test", []);
                    if (opened)
                        await run;
                    else
                        await Assert.ThatAsync(async () => await run, Throws.TypeOf<InvalidOperationException>());
                    var expected = opened ? report ?? AgentAuthState.Unknown
                        : report == AgentAuthState.Unauthenticated ? AgentAuthState.Unauthenticated : AgentAuthState.Unknown;
                    Assert.That(runtime.GetAuthState(provider.Id), Is.EqualTo(expected),
                        $"{before}, then ({report}, opened: {opened}), on the thread that began with {opens[start]}");
                    before = $"({report}, opened: {opened})";
                    next = (next + step) % opens.Length;
                }
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task SwitchingProvidersHandsOffOnlyBoundedConversationAfterTheLastClear()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-handoff-");
        try
        {
            var bridge = new PermissionBridge();
            var store = new AgentThreadStore(directory.FullName);
            await using var runtime = new AgentRuntimeManager(bridge, store);
            var codex = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            var claude = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await runtime.CreateThreadAsync(project, codex, "Opening", AgentPermissionMode.FullAccess);
            await RunTurnAsync(runtime, project, thread.Id, codex, "discard this earlier instruction", []);
            await runtime.ClearContextAsync(project, thread.Id);
            var turn = await RunTurnAsync(runtime, project, thread.Id, codex, "Keep the title in the safe area", []);
            MediaTime start = MediaTime.FromFrames(1, new Rational(30000, 1001));
            MediaTime end = MediaTime.FromFrames(10, new Rational(30, 1));
            var range = new AgentReviewNote(Guid.NewGuid(), start.ToSeconds(), EndSeconds: end.ToSeconds());
            // The notes that went along with a message are told with it.
            await store.AppendAsync(project, new AgentUserMessage(thread.Id, turn.TurnId, DateTimeOffset.UtcNow, "Review notes · 3", Notes:
            [
                new(Guid.NewGuid(), 2.4, "Too close to the edge", Region: new(12.5, 8, 300, 40), Elements: [new("id", "Title")]),
                new(Guid.NewGuid(), 4, EndSeconds: 6.5, Elements: []),
                range
            ]));
            await store.AppendAsync(project, new AgentAssistantMessageCompleted(thread.Id, turn.TurnId, DateTimeOffset.UtcNow,
                "The updated title stays in the safe area.\n" + new string('a', 2_000)));
            var (switched, change) = await runtime.SetProviderAsync(project, thread.Id, claude.Id, "sonnet", "high");
            Assert.Multiple(() =>
            {
                Assert.That(switched.ExternalSessionId, Is.Null);
                Assert.That(switched.RestorePreviousMessages, Is.True);
                Assert.That(switched.Model, Is.EqualTo("sonnet"));
                Assert.That(switched.ReasoningEffort, Is.EqualTo("high"));
                Assert.That(change, Is.TypeOf<AgentThreadProviderChanged>());
            });
            await RunTurnAsync(runtime, project, thread.Id, claude, "Continue with the opening", []);
            var handoff = bridge.LastRequest!.PreviousMessages!;
            Assert.Multiple(() =>
            {
                Assert.That(bridge.Closed.Count, Is.EqualTo(2));
                Assert.That(bridge.LastOpen, Is.Not.Null);
                Assert.That(bridge.LastOpen!.Provider, Is.EqualTo(AgentProviderKind.ClaudeCode));
                Assert.That(bridge.LastOpen.ExternalSessionId, Is.Null);
                Assert.That(handoff.Select(message => message.Role), Is.EqualTo(new[] { "user", "user", "assistant" }));
                Assert.That(handoff[0].Text, Is.EqualTo("Keep the title in the safe area"));
                Assert.That(handoff[1].Text, Is.EqualTo("Review notes · 3\n- 2.4 s at 12.5, 8, 300 x 40 (Title id): Too close to the edge\n- 4-6.5 s\n- " + range.Describe()));
                string[] times = handoff[1].Text.Split('\n')[^1][2..^2].Split('-');
                Assert.That(times[1], Is.EqualTo("0.3333333333333333"));
                Assert.That(times.Select(time => MediaTime.FromSeconds(double.Parse(time, CultureInfo.InvariantCulture))),
                    Is.EqualTo(new[] { start, end }));
                Assert.That(handoff[2].Text, Does.StartWith("The updated title stays in the safe area.\na").And.EndsWith("…"));
                Assert.That(handoff[2].Text, Has.Length.EqualTo(2_000));
            });
            await RunTurnAsync(runtime, project, thread.Id, claude, "Another turn", []);
            Assert.That(bridge.LastRequest!.PreviousMessages, Is.Null);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    // The project is on two computers, and the thread has come from the other one.
    [Test]
    public async Task AThreadOfAnotherComputerGoesOnInANewSessionWithItsMessages()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-moved-");
        try
        {
            var bridge = new PermissionBridge();
            var there = new AgentThreadStore(Path.Combine(directory.FullName, "there"));
            var here = new AgentThreadStore(Path.Combine(directory.FullName, "here"));
            var claude = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await there.CreateAsync(project, claude.Id, "Opening", AgentPermissionMode.Auto);
            Guid turn = Guid.NewGuid();
            foreach (AgentTimelineEvent entry in new AgentTimelineEvent[]
                     {
                         new AgentTurnStarted(thread.Id, turn, DateTimeOffset.UtcNow),
                         new AgentUserMessage(thread.Id, turn, DateTimeOffset.UtcNow, "Add a title"),
                         new AgentSessionStateChanged(thread.Id, turn, DateTimeOffset.UtcNow, AgentSessionState.Open, "session"),
                         new AgentTurnCompleted(thread.Id, turn, DateTimeOffset.UtcNow)
                     })
                await there.AppendAsync(project, entry);
            string transcript = AgentSharedTranscript.Create(await there.ReadLinesAsync(project, thread.Id, default));
            await here.TakeSharedAsync(project, [new AgentSharedChange(thread.Id, AgentThreadStore.WithoutOwn((await there.GetAsync(project, thread.Id))!), transcript)],
                "Studio PC", AgentPermissionMode.Auto, default);
            await using var runtime = new AgentRuntimeManager(bridge, here);
            var events = new List<AgentTimelineEvent>();
            var callbacks = s_callbacks with { Timeline = events.Add };

            await RunTurnAsync(runtime, project, thread.Id, claude, "Change it", [], callbacks);
            var first = (bridge.LastOpen, bridge.LastRequest);
            await RunTurnAsync(runtime, project, thread.Id, claude, "Once more", [], callbacks);

            Assert.Multiple(async () =>
            {
                Assert.That(transcript, Does.Contain("Add a title").And.Not.Contain("sessionStateChanged"));
                Assert.That(first.LastOpen!.ExternalSessionId, Is.Null);
                Assert.That(first.LastRequest!.PreviousMessages, Is.EqualTo(new[] { new AgentConversationMessage("user", "Add a title") }));
                Assert.That(bridge.LastRequest!.PreviousMessages, Is.Null);
                Assert.That(events[0], Is.TypeOf<AgentThreadMoved>().With.Property(nameof(AgentThreadMoved.Computer)).EqualTo("Studio PC"));
                Assert.That(events.OfType<AgentThreadMoved>().Count(), Is.EqualTo(1));
                Assert.That((await here.ReadTimelineAsync(project, thread.Id)).OfType<AgentThreadMoved>().Count(), Is.EqualTo(1));
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task HandsOffTheFirstMessageAndTheLastOnesThatFitTheBudget()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-handoff-budget-");
        try
        {
            var bridge = new PermissionBridge();
            var store = new AgentThreadStore(directory.FullName);
            await using var runtime = new AgentRuntimeManager(bridge, store);
            var codex = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            var claude = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await runtime.CreateThreadAsync(project, codex, "Opening", AgentPermissionMode.FullAccess);
            for (int i = 0; i < 40; i++)
                await store.AppendAsync(project, new AgentUserMessage(thread.Id, Guid.NewGuid(), DateTimeOffset.UtcNow, $"Prompt {i} " + new string('a', 990)));
            await runtime.SetProviderAsync(project, thread.Id, claude.Id, null, null);
            await RunTurnAsync(runtime, project, thread.Id, claude, "Continue", []);

            var handoff = bridge.LastRequest!.PreviousMessages!;
            Assert.That(handoff.Select(message => message.Text.Split(' ')[1]),
                Is.EqualTo(new[] { "0" }.Concat(Enumerable.Range(16, 24).Select(i => i.ToString()))));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ANewSessionIsToldAgainOfTheEditsThatStayed()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-kept-edits-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var codex = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            var claude = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            string[] edits = ["Element 'Fade': added"];
            var thread = await runtime.CreateThreadAsync(project, codex, "Opening", AgentPermissionMode.FullAccess);
            await RunTurnAsync(runtime, project, thread.Id, codex, "Add a title", []);
            var fade = await RunTurnAsync(runtime, project, thread.Id, codex, "Add a fade", []);
            await runtime.RewindTurnAsync(project, thread.Id, fade.TurnId, keptEdits: edits);

            var told = new List<IReadOnlyList<string>?>();
            foreach (var provider in new[] { codex, codex, claude, claude })
            {
                if (provider == claude && told.Count == 2)
                    await runtime.SetProviderAsync(project, thread.Id, claude.Id, null, null);
                await RunTurnAsync(runtime, project, thread.Id, provider, "Go on", []);
                told.Add(bridge.LastRequest!.KeptEdits);
            }
            Assert.That(told, Is.EqualTo(new[] { edits, null, edits, null }));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task SuppliesRetainedConversationOnceAfterRewindAndRecordsWallClockMetrics()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-retry-");
        try
        {
            var bridge = new PermissionBridge();
            await using var manager = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await manager.CreateThreadAsync(project, provider, "Thread", AgentPermissionMode.FullAccess);
            await RunTurnAsync(manager, project, thread.Id, provider, "First", []);
            var next = await RunTurnAsync(manager, project, thread.Id, provider, "Second", []);
            await manager.RewindTurnAsync(project, thread.Id, next.TurnId);
            await RunTurnAsync(manager, project, thread.Id, provider, "Retry", []);
            Assert.Multiple(() =>
            {
                Assert.That(bridge.LastOpen!.ExternalSessionId, Is.Null);
                Assert.That(bridge.LastRequest!.PreviousMessages, Is.EqualTo(new[] { new AgentConversationMessage("user", "First") }));
            });

            await RunTurnAsync(manager, project, thread.Id, provider, "Follow-up", []);
            Assert.That(bridge.LastRequest!.PreviousMessages, Is.Null);
            var completed = (await manager.LoadTimelineAsync(project, thread.Id)).OfType<AgentTurnCompleted>().Last();
            Assert.Multiple(() =>
            {
                Assert.That(completed.DurationMs, Is.GreaterThanOrEqualTo(0));
                Assert.That(completed.InputTokens, Is.EqualTo(200));
                Assert.That(completed.OutputTokens, Is.EqualTo(50));
                Assert.That(completed.CachedInputTokens, Is.EqualTo(125));
                Assert.That(completed.Model, Is.EqualTo("test-model"));
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ClosesTheLeastRecentlyUsedIdleProviderSessions()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-idle-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var threads = new List<AgentThreadMetadata>();
            for (int i = 0; i < 5; i++)
            {
                var thread = await runtime.CreateThreadAsync(project, provider, $"Thread {i}", AgentPermissionMode.FullAccess);
                await RunTurnAsync(runtime, project, thread.Id, provider, "Review the cut", []);
                threads.Add(thread);
            }
            Assert.That(bridge.Closed, Is.EqualTo(new[] { threads[0].Id, threads[1].Id }));

            await RunTurnAsync(runtime, project, threads[0].Id, provider, "Review the cut again", []);
            Assert.Multiple(() =>
            {
                Assert.That(bridge.LastOpen!.ThreadId, Is.EqualTo(threads[0].Id));
                Assert.That(bridge.Closed, Is.EqualTo(new[] { threads[0].Id, threads[1].Id, threads[2].Id }));
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ASessionWithACommandInTheBackgroundIsNotIdleUntilTheCommandEnds()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-background-idle-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var threads = new List<AgentThreadMetadata>();
            for (int i = 0; i < 5; i++)
                threads.Add(await runtime.CreateThreadAsync(project, provider, $"Thread {i}", AgentPermissionMode.FullAccess));
            Guid working = threads[0].Id;
            bridge.OnRunTurn = (request, emit) =>
            {
                if (request.ThreadId == working)
                    emit(Work(working, [new AgentBackgroundCall(request.TurnId, "render")]));
                return null;
            };
            foreach (var thread in threads)
                await RunTurnAsync(runtime, project, thread.Id, provider, "Render it", []);
            Assert.Multiple(() =>
            {
                Assert.That(bridge.ClosedSnapshot(), Is.EqualTo(new[] { threads[1].Id }), "The oldest session works, so the next one closes.");
                Assert.That(runtime.GetBackgroundWork(working)!.Running.Single().ToolCallId, Is.EqualTo("render"));
                Assert.That(runtime.GetBackgroundWork(threads[4].Id), Is.Null);
            });

            bridge.Emit(Work(working, []));
            await WaitUntilAsync(() => bridge.ClosedSnapshot().Contains(working));
            Assert.Multiple(() =>
            {
                Assert.That(bridge.ClosedSnapshot(), Is.EqualTo(new[] { threads[1].Id, working }), "It is one idle session too many now.");
                Assert.That(runtime.GetBackgroundWork(working), Is.Null);
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task TheLimitsOfAPlanAreOneStateForEveryThreadOfAProvider()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-limits-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var claude = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! };
            var codex = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            AgentUsageLimit[] limits = [new(62, 300), new(31, 10080)];
            var changed = new ConcurrentQueue<string>();
            runtime.UsageLimitsChanged += changed.Enqueue;
            bridge.OnRunTurn = (request, emit) =>
            {
                emit(new AgentUsageLimitsChanged(request.ThreadId, null, DateTimeOffset.UtcNow, limits));
                return null;
            };
            var thread = await runtime.CreateThreadAsync(project, claude, "Cut", AgentPermissionMode.FullAccess);
            await RunTurnAsync(runtime, project, thread.Id, claude, "Cut it", []);
            var stored = await runtime.LoadTimelineAsync(project, thread.Id);
            Assert.Multiple(() =>
            {
                Assert.That(changed, Is.EqualTo(new[] { claude.Id }));
                Assert.That(runtime.GetUsageLimits(claude.Id)!.Limits, Is.EqualTo(limits));
                Assert.That(runtime.GetUsageLimits(codex.Id), Is.Null);
                Assert.That(stored.OfType<AgentUsageLimitsChanged>(), Is.Empty);
            });

            // A provider that has just reported is not asked. Another one is, once, whether or not it answers.
            var asked = new ConcurrentQueue<AgentUsageLimitRequest>();
            bridge.OnReadUsageLimitsAsync = request =>
            {
                asked.Enqueue(request);
                return Task.FromException<IReadOnlyList<AgentUsageLimit>>(new IOException("The provider did not answer."));
            };
            bridge.HasNode = false;
            await runtime.RequestUsageLimitsAsync(codex);
            Assert.That(asked, Is.Empty, "The limits are not worth the download of Node.js.");
            bridge.HasNode = true;
            await runtime.RequestUsageLimitsAsync(claude, thread.Id);
            await runtime.RequestUsageLimitsAsync(codex);
            await runtime.RequestUsageLimitsAsync(codex);
            await runtime.RequestUsageLimitsAsync(new AgentProviderDescriptor("acp", AgentProviderKind.Acp, "ACP", Environment.ProcessPath!));
            Assert.That(asked.Select(request => (request.Provider, request.WorkingDirectory)),
                Is.EqualTo(new[] { (AgentProviderKind.Codex, directory.FullName) }), "The project's own settings are left out of it.");
            Assert.That(runtime.GetUsageLimits(codex.Id), Is.Null);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AnAgentNamesAThreadThatTheUserHasNotNamed()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-names-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var named = new ConcurrentQueue<(string Project, Guid Thread, string Title)>();
            runtime.ThreadNamed += (path, thread) => named.Enqueue((path, thread.Id, thread.Title));
            string name = "";
            bridge.OnRunTurn = (request, emit) =>
            {
                emit(new AgentSessionTitleChanged(request.ThreadId, null, DateTimeOffset.UtcNow, name));
                emit(new AgentTurnCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow));
                return null;
            };
            async Task<AgentThreadMetadata> NameAsync(Guid thread, string title)
            {
                name = title;
                await RunTurnAsync(runtime, project, thread, provider, "Go on", []);
                var stored = await runtime.LoadTimelineAsync(project, thread);
                Assert.That(stored.OfType<AgentSessionTitleChanged>(), Is.Empty);
                return (await runtime.ListThreadsAsync(project)).Single(item => item.Id == thread);
            }

            var line = await runtime.CreateThreadAsync(project, provider, "Please make", hasAutomaticTitle: true);
            Assert.That((await NameAsync(line.Id, "  Kissa Mori\topener \n\nDone")).Title, Is.EqualTo("Kissa Mori opener"));
            Assert.That((await NameAsync(line.Id, " \n")).Title, Is.EqualTo("Kissa Mori opener"));
            // The agent may think better of it.
            Assert.That((await NameAsync(line.Id, "\"" + new string('長', 70) + "\"")).Title, Is.EqualTo(new string('長', 59) + "…"));
            var placeholder = await runtime.CreateThreadAsync(project, provider, "New thread", hasPlaceholderTitle: true);
            var taken = await NameAsync(placeholder.Id, "Greeting");
            Assert.That((taken.Title, taken.HasPlaceholderTitle, taken.HasAutomaticTitle), Is.EqualTo(("Greeting", false, true)));
            Assert.That(named.Select(item => item.Thread), Is.EqualTo(new[] { line.Id, line.Id, placeholder.Id }));
            Assert.That(named.Last(), Is.EqualTo((project, placeholder.Id, "Greeting")));

            named.Clear();
            await runtime.RenameThreadAsync(project, line.Id, "Mine");
            Assert.That((await NameAsync(line.Id, "Kissa Mori opener")).Title, Is.EqualTo("Mine"));
            var older = await runtime.CreateThreadAsync(project, provider, "From before");
            Assert.That((await NameAsync(older.Id, "Something else")).Title, Is.EqualTo("From before"));
            Assert.That(named, Is.Empty);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task APredictedMessageIsKnownUntilTheNextTurnBegins()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-prediction-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName)) { PredictsNextMessages = true };
            var provider = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await runtime.CreateThreadAsync(project, provider, "Cut", AgentPermissionMode.FullAccess);
            var received = new ConcurrentQueue<AgentTimelineEvent>();
            runtime.BackgroundEventReceived += (_, entry) => received.Enqueue(entry);
            void Predict(Guid turn, string text) => bridge.Emit(new AgentNextMessagePredicted(thread.Id, turn, DateTimeOffset.UtcNow, text));
            // What is recorded goes the way of the events, after those that came before it.
            Task SettleAsync() => runtime.RecordNoticeAsync(project, new AgentErrorNotice(thread.Id, null, DateTimeOffset.UtcNow, "Settled"));
            Guid previous = default;
            string? before = null;
            string? during = null;
            bridge.OnRunTurnAsync = async (request, emit, _) =>
            {
                await SettleAsync();
                before = runtime.GetPredictedMessage(thread.Id);
                emit(new AgentTurnStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow));
                // About the turn before this one, and too late.
                Predict(previous, "Late");
                await SettleAsync();
                during = runtime.GetPredictedMessage(thread.Id);
                previous = request.TurnId;
                // It can come before the turn is seen to have ended.
                Predict(request.TurnId, $"After {request.Text}");
                emit(new AgentTurnCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow));
                return new AgentTurnSummary(request.TurnId, AgentTurnStatus.Completed);
            };
            await RunTurnAsync(runtime, project, thread.Id, provider, "one", []);
            Assert.That(bridge.LastOpen!.PredictsNextMessage, Is.True);
            Assert.That((before, during, runtime.GetPredictedMessage(thread.Id)), Is.EqualTo(((string?)null, (string?)null, "After one")));
            runtime.PredictsNextMessages = false;
            await RunTurnAsync(runtime, project, thread.Id, provider, "two", []);
            Assert.That(bridge.LastOpen!.PredictsNextMessage, Is.False);
            Assert.That((before, during, runtime.GetPredictedMessage(thread.Id)), Is.EqualTo(("After one", (string?)null, "After two")));
            Assert.That(received.OfType<AgentNextMessagePredicted>().Select(entry => entry.Text), Is.EqualTo(new[] { "After one", "After two" }));
            Assert.That((await runtime.LoadTimelineAsync(project, thread.Id)).OfType<AgentNextMessagePredicted>(), Is.Empty);
            await runtime.CloseSessionsAsync(project);
            Assert.That((bridge.Closed.Count, runtime.GetPredictedMessage(thread.Id)), Is.EqualTo((1, "After two")));

            // Another session would end the commands that this one has in the background.
            Task WorkAsync(params AgentBackgroundCall[] running)
            {
                bridge.Emit(new AgentBackgroundWorkChanged(thread.Id, null, DateTimeOffset.UtcNow, running, WaitsForTurn: false));
                return SettleAsync();
            }
            await WorkAsync(new AgentBackgroundCall(previous, "render"));
            runtime.PredictsNextMessages = true;
            await RunTurnAsync(runtime, project, thread.Id, provider, "three", []);
            Assert.That(bridge.LastOpen!.PredictsNextMessage, Is.False);
            await WorkAsync();
            await RunTurnAsync(runtime, project, thread.Id, provider, "four", []);
            Assert.That(bridge.LastOpen!.PredictsNextMessage, Is.True);

            await runtime.ClearContextAsync(project, thread.Id);
            Assert.That(runtime.GetPredictedMessage(thread.Id), Is.Null);

            var codex = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            var other = await runtime.CreateThreadAsync(project, codex, "Cut", AgentPermissionMode.FullAccess);
            await RunTurnAsync(runtime, project, other.Id, codex, "one", []);
            Assert.That(bridge.LastOpen!.PredictsNextMessage, Is.False, "It cannot.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ASessionStartsAnewOnceTheInstructionsOfItsProjectHaveChanged()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-instructions-");
        string? sessionId = "saved-id";
        try
        {
            var bridge = new PermissionBridge
            {
                OnRunTurn = (request, emit) =>
                {
                    emit(new AgentTurnStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow));
                    emit(new AgentSessionStateChanged(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, AgentSessionState.Open, sessionId));
                    emit(new AgentTurnCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow));
                    return new AgentTurnSummary(request.TurnId, AgentTurnStatus.Completed);
                }
            };
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            void Write(string file, string text) => File.WriteAllText(Path.Combine(directory.FullName, file), text);
            Write("AGENTS.md", "Titles are white");
            var thread = await runtime.CreateThreadAsync(project, provider, "Cut", AgentPermissionMode.FullAccess);
            await RunTurnAsync(runtime, project, thread.Id, provider, "one", []);
            await RunTurnAsync(runtime, project, thread.Id, provider, "two", []);
            Assert.That(bridge.Closed, Is.Empty);

            Write("AGENTS.md", "Titles are black");
            await RunTurnAsync(runtime, project, thread.Id, provider, "three", []);
            Assert.That(bridge.Closed, Is.EqualTo(new[] { thread.Id }));
            Assert.That(bridge.LastOpen!.ExternalSessionId, Is.EqualTo("saved-id"));

            // Another session would end the commands that this one has in the background.
            Task WorkAsync(params AgentBackgroundCall[] running)
            {
                bridge.Emit(new AgentBackgroundWorkChanged(thread.Id, null, DateTimeOffset.UtcNow, running, WaitsForTurn: false));
                // What is recorded goes the way of the events, after those that came before it.
                return runtime.RecordNoticeAsync(project, new AgentErrorNotice(thread.Id, null, DateTimeOffset.UtcNow, "Settled"));
            }
            await WorkAsync(new AgentBackgroundCall(Guid.NewGuid(), "render"));
            Write("CLAUDE.md", "@AGENTS.md");
            await RunTurnAsync(runtime, project, thread.Id, provider, "four", []);
            Assert.That(bridge.Closed, Has.Count.EqualTo(1));
            await WorkAsync();
            await RunTurnAsync(runtime, project, thread.Id, provider, "five", []);
            Assert.That(bridge.Closed, Has.Count.EqualTo(2));
            await RunTurnAsync(runtime, project, thread.Id, provider, "six", []);
            Assert.That(bridge.Closed, Has.Count.EqualTo(2));

            // One without an ID could not be taken up again.
            sessionId = null;
            var acp = new AgentProviderDescriptor("acp", AgentProviderKind.Acp, "ACP", Environment.ProcessPath!);
            var other = await runtime.CreateThreadAsync(project, acp, "Cut", AgentPermissionMode.FullAccess);
            await RunTurnAsync(runtime, project, other.Id, acp, "one", []);
            Write("AGENTS.md", "Titles are red");
            await RunTurnAsync(runtime, project, other.Id, acp, "two", []);
            Assert.That(bridge.Closed, Has.Count.EqualTo(2));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ATitleIsMadeAnewFromTheConversationAsItIs()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-regenerate-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.CreateSubdirectory("work").FullName, "project.beutl");
            var thread = await runtime.CreateThreadAsync(project, provider, "First line", model: "gpt-6.2-sol", hasAutomaticTitle: true);
            bridge.OnGenerateTextAsync = _ => throw new AssertionException("There is nothing to name yet.");
            Assert.That((await runtime.RegenerateTitleAsync(project, thread.Id, provider)).Title, Is.EqualTo("First line"));

            bridge.OnRunTurn = (request, emit) =>
            {
                emit(new AgentUserMessage(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, request.Text));
                emit(new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "Done:\n" + new string('x', 900)));
                emit(new AgentTurnCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow));
                return new AgentTurnSummary(request.TurnId, AgentTurnStatus.Completed);
            };
            string[] messages = ["Kissa Mori の\nオープナーを作って", .. Enumerable.Range(2, 8).Select(i => $"Step {i}"), "Now the credits"];
            foreach (string message in messages)
                await RunTurnAsync(runtime, project, thread.Id, provider, message, []);

            AgentTextRequest? asked = null;
            bridge.OnGenerateTextAsync = request =>
            {
                asked = request;
                return Task.FromResult("\"Kissa Mori credits\"\n");
            };
            var renamed = await runtime.RegenerateTitleAsync(project, thread.Id, provider);
            Assert.Multiple(() =>
            {
                Assert.That((renamed.Title, renamed.HasAutomaticTitle), Is.EqualTo(("Kissa Mori credits", false)));
                Assert.That((asked!.Provider, asked.Model, asked.WorkingDirectory), Is.EqualTo((provider.Kind, "gpt-6.2-sol", directory.FullName)));
                Assert.That(asked.Prompt, Does.Contain("user: Kissa Mori の オープナーを作って\n").And.Contain("user: Now the credits\nassistant: Done: xxx"));
                Assert.That(asked.Prompt, Does.Not.Contain("Step 2").And.Length.LessThan(6_000));
            });

            // The name that the user typed meanwhile wins, and one that did not come changes nothing.
            var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.OnGenerateTextAsync = _ => answer.Task;
            var regenerating = runtime.RegenerateTitleAsync(project, thread.Id, provider);
            await runtime.RenameThreadAsync(project, thread.Id, "Mine");
            answer.SetResult("Kissa Mori end titles");
            Assert.That((await regenerating).Title, Is.EqualTo("Mine"));
            bridge.OnGenerateTextAsync = _ => Task.FromResult(" \n");
            Assert.That(async () => await runtime.RegenerateTitleAsync(project, thread.Id, provider), Throws.InvalidOperationException);
            Assert.That((await runtime.ListThreadsAsync(project)).Single().Title, Is.EqualTo("Mine"));

            // The name that the agent gives its session meanwhile does not win.
            await runtime.RenameThreadAsync(project, thread.Id, "First line", isAutomatic: true);
            var asking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var named = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            runtime.ThreadNamed += (_, _) => named.TrySetResult();
            var late = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.OnGenerateTextAsync = _ =>
            {
                asking.TrySetResult();
                return late.Task;
            };
            regenerating = runtime.RegenerateTitleAsync(project, thread.Id, provider);
            await asking.Task.WaitAsync(TestLimits.Hang);
            bridge.Emit(new AgentSessionTitleChanged(thread.Id, null, DateTimeOffset.UtcNow, "The agent's name"));
            await named.Task.WaitAsync(TestLimits.Hang);
            late.SetResult("Kissa Mori end titles");
            renamed = await regenerating;
            Assert.That((renamed.Title, renamed.HasAutomaticTitle), Is.EqualTo(("Kissa Mori end titles", false)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ATurnThatEndsWhileTheLimitsAreReadHasTheLastWord()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-limits-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var codex = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            AgentUsageLimit[] reached = [new(100, 300, IsReached: true)];
            bridge.OnRunTurn = (request, emit) =>
            {
                emit(new AgentUsageLimitsChanged(request.ThreadId, null, DateTimeOffset.UtcNow, reached));
                return null;
            };
            var answer = new TaskCompletionSource<IReadOnlyList<AgentUsageLimit>>(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.OnReadUsageLimitsAsync = _ => answer.Task;
            Task reading = runtime.RequestUsageLimitsAsync(codex);
            var thread = await runtime.CreateThreadAsync(project, codex, "Cut", AgentPermissionMode.FullAccess);
            await RunTurnAsync(runtime, project, thread.Id, codex, "Cut it", []);
            answer.SetResult([new(99, 300)]);
            await reading;
            Assert.That(runtime.GetUsageLimits(codex.Id)!.Limits, Is.EqualTo(reached));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ACommandThatOutlivesItsTurnCanBeStoppedAndTellsHowItEnds()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-background-late-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await runtime.CreateThreadAsync(project, provider, "Render", AgentPermissionMode.FullAccess);
            var received = new ConcurrentQueue<(string Project, AgentTimelineEvent Entry)>();
            runtime.BackgroundEventReceived += (path, entry) => received.Enqueue((path, entry));
            bridge.OnRunTurn = (request, emit) =>
            {
                emit(Work(thread.Id, [new AgentBackgroundCall(request.TurnId, "render")]));
                return null;
            };
            var turn = await RunTurnAsync(runtime, project, thread.Id, provider, "Render it", []);
            bridge.OnStopTask = (_, _, _) => AgentBackgroundStopResult.Requested;
            Assert.That(await runtime.StopBackgroundTaskAsync(thread.Id, turn.TurnId, "other"), Is.EqualTo(AgentBackgroundStopResult.Unavailable));
            Assert.That(await runtime.StopBackgroundTaskAsync(thread.Id, turn.TurnId, "render"), Is.EqualTo(AgentBackgroundStopResult.Requested));

            var ended = new AgentToolCallCompleted(thread.Id, turn.TurnId, DateTimeOffset.UtcNow, "render", AgentToolStatus.Cancelled);
            bridge.Emit(ended);
            bridge.Emit(Work(thread.Id, []));
            await WaitUntilAsync(() => runtime.GetBackgroundWork(thread.Id) is null);
            Assert.Multiple(async () =>
            {
                Assert.That(received.Select(item => item.Entry.GetType()), Is.EqualTo(new[]
                    { typeof(AgentBackgroundWorkChanged), typeof(AgentToolCallCompleted), typeof(AgentBackgroundWorkChanged) }));
                Assert.That(received.Select(item => item.Project), Is.All.EqualTo(project));
                var stored = await runtime.LoadTimelineAsync(project, thread.Id);
                Assert.That(stored.Last(), Is.EqualTo(ended));
                Assert.That(stored.OfType<AgentBackgroundWorkChanged>(), Is.Empty);
                Assert.That(await runtime.StopBackgroundTaskAsync(thread.Id, turn.TurnId, "render"),
                    Is.EqualTo(AgentBackgroundStopResult.Unavailable));
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ATurnForWhatTheAgentDoesByItselfOnlyUsesTheOpenSession()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-continuation-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await runtime.CreateThreadAsync(project, provider, "Render", AgentPermissionMode.FullAccess);
            await RunTurnAsync(runtime, project, thread.Id, provider, "Render it", []);
            int opened = bridge.Opened;
            bridge.Emit(Work(thread.Id, [], waitsForTurn: true));
            await WaitUntilAsync(() => runtime.GetBackgroundWork(thread.Id)?.WaitsForTurn == true);

            bridge.OnRunTurn = (request, emit) =>
            {
                emit(new AgentTurnStarted(thread.Id, request.TurnId, DateTimeOffset.UtcNow) { IsContinuation = true });
                emit(Work(thread.Id, []));
                emit(new AgentTurnCompleted(thread.Id, request.TurnId, DateTimeOffset.UtcNow));
                return new AgentTurnSummary(request.TurnId, AgentTurnStatus.Completed);
            };
            var continuation = new AgentTurnRequest(thread.Id, Guid.NewGuid(), "") { IsContinuation = true };
            await runtime.RunTurnAsync(project, provider, continuation, [], s_callbacks);
            var stored = (await runtime.LoadTimelineAsync(project, thread.Id)).Where(entry => entry.TurnId == continuation.TurnId).ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(bridge.LastRequest!.IsContinuation, Is.True);
                Assert.That(bridge.Opened, Is.EqualTo(opened));
                Assert.That(stored, Has.Length.EqualTo(2));
                Assert.That(((AgentTurnStarted)stored[0]).IsContinuation, Is.True);
            });

            // Its session closes just before the turn comes to it.
            bridge.Emit(Work(thread.Id, [], waitsForTurn: true));
            bridge.OnRunTurn = (_, _) => throw new AgentRpcException(-32000, "The agent session is closed.");
            var late = new AgentTurnRequest(thread.Id, Guid.NewGuid(), "") { IsContinuation = true };
            Assert.That((await runtime.RunTurnAsync(project, provider, late, [], s_callbacks)).Status, Is.EqualTo(AgentTurnStatus.Completed));
            Assert.That(runtime.GetBackgroundWork(thread.Id), Is.Null, "It would only fail again.");
            Assert.That((await runtime.LoadTimelineAsync(project, thread.Id)).Where(entry => entry.TurnId == late.TurnId), Is.Empty);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ClosingTheSessionsOfAProjectEndsTheirCommandsButNoRunningTurn()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-close-project-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            string other = Path.Combine(directory.FullName, "other.beutl");
            var working = await runtime.CreateThreadAsync(project, provider, "Works", AgentPermissionMode.FullAccess);
            var running = await runtime.CreateThreadAsync(project, provider, "Runs", AgentPermissionMode.FullAccess);
            var elsewhere = await runtime.CreateThreadAsync(other, provider, "Elsewhere", AgentPermissionMode.FullAccess);
            await RunTurnAsync(runtime, project, working.Id, provider, "Render it", []);
            await RunTurnAsync(runtime, other, elsewhere.Id, provider, "Render it", []);
            bridge.Emit(Work(working.Id, [new AgentBackgroundCall(Guid.NewGuid(), "render")]));
            await WaitUntilAsync(() => runtime.GetBackgroundWork(working.Id) is not null);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.OnRunTurnAsync = async (_, _, ct) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
                return null;
            };
            var turn = RunTurnAsync(runtime, project, running.Id, provider, "Cut it", []);
            await started.Task.WaitAsync(TestLimits.Hang);

            await runtime.CloseSessionsAsync(project);
            // The bridge said nothing about the command, as after its worker crashed.
            await WaitUntilAsync(() => runtime.GetBackgroundWork(working.Id) is null);
            Assert.That(bridge.ClosedSnapshot(), Is.EqualTo(new[] { working.Id }));

            var closing = runtime.CloseSessionAsync(project, running.Id);
            Assert.That(closing.IsCompleted, Is.False, "It waits for the turn to end.");
            release.TrySetResult();
            await turn;
            await closing.WaitAsync(TestLimits.Hang);
            Assert.That(bridge.ClosedSnapshot(), Is.EqualTo(new[] { working.Id, running.Id }));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AnAgentWithACommandInTheBackgroundIsToldOfAnotherModelAtOnceAndItsSessionClosesOnceItHasBeen()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-model-work-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await runtime.CreateThreadAsync(project, provider, "Works", AgentPermissionMode.FullAccess);
            await RunTurnAsync(runtime, project, thread.Id, provider, "Render it", []);
            var told = new ConcurrentQueue<(string?, string?)>();
            var telling = new TaskCompletionSource();
            bridge.OnSetModelAsync = (model, effort) =>
            {
                told.Enqueue((model, effort));
                return telling.Task;
            };
            await runtime.SetModelAsync(project, thread.Id, "sonnet", "low");
            Assert.That(told, Is.Empty, "The next message opens the session with it.");

            bridge.Emit(Work(thread.Id, [new AgentBackgroundCall(Guid.NewGuid(), "render")]));
            await WaitUntilAsync(() => runtime.GetBackgroundWork(thread.Id) is not null);
            var changing = runtime.SetModelAsync(project, thread.Id, "opus", "high");
            await WaitUntilAsync(() => !told.IsEmpty);
            var closing = runtime.CloseSessionsAsync(project);
            Assert.That((changing.IsCompleted, closing.IsCompleted), Is.EqualTo((false, false)));
            telling.SetResult();
            await changing;
            await closing.WaitAsync(TestLimits.Hang);
            Assert.That(told, Is.EqualTo(new[] { ("opus", "high") }));
            Assert.That(bridge.ClosedSnapshot(), Is.EqualTo(new[] { thread.Id }));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static AgentBackgroundWorkChanged Work(Guid threadId, AgentBackgroundCall[] running, bool waitsForTurn = false)
        => new(threadId, null, DateTimeOffset.UtcNow, running, waitsForTurn);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TestLimits.Hang);
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    [Test]
    public async Task OpeningAFourthSessionCountsItAndClosesTheOldestIdleSession()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-idle-open-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var threads = new List<AgentThreadMetadata>();
            for (int i = 0; i < 4; i++)
                threads.Add(await runtime.CreateThreadAsync(project, provider, $"Thread {i}", AgentPermissionMode.FullAccess));
            for (int i = 0; i < 3; i++)
                await RunTurnAsync(runtime, project, threads[i].Id, provider, "Idle", []);
            Assert.Multiple(() =>
            {
                Assert.That(bridge.ClosedSnapshot(), Is.Empty);
                Assert.That(bridge.OpenCount, Is.EqualTo(3));
            });

            var fourthStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFourth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.OnRunTurnAsync = async (request, _, ct) =>
            {
                if (request.ThreadId != threads[3].Id)
                    return null;
                fourthStarted.TrySetResult();
                await releaseFourth.Task.WaitAsync(ct).ConfigureAwait(false);
                return null;
            };
            Task<AgentTurnSummary> fourth = RunTurnAsync(runtime, project, threads[3].Id, provider, "Fourth", []);
            await fourthStarted.Task.WaitAsync(TestLimits.Hang);
            Assert.Multiple(() =>
            {
                Assert.That(bridge.ClosedSnapshot(), Is.EqualTo(new[] { threads[0].Id }));
                Assert.That(bridge.OpenCount, Is.EqualTo(3));
            });

            releaseFourth.TrySetResult();
            Assert.That((await fourth.WaitAsync(TestLimits.Hang)).Status, Is.EqualTo(AgentTurnStatus.Completed));
            Assert.Multiple(() =>
            {
                Assert.That(bridge.ClosedSnapshot(), Is.EqualTo(new[] { threads[0].Id }));
                Assert.That(bridge.OpenCount, Is.EqualTo(3));
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task FinishingConcurrentTurnsTrimsIdleProviderSessions()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-idle-turns-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var threads = new List<AgentThreadMetadata>();
            for (int i = 0; i < 5; i++)
                threads.Add(await runtime.CreateThreadAsync(project, provider, $"Thread {i}", AgentPermissionMode.FullAccess));

            int started = 0;
            var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.OnRunTurnAsync = async (request, _, ct) =>
            {
                if (Interlocked.Increment(ref started) == threads.Count)
                    allStarted.TrySetResult();
                await release.Task.WaitAsync(ct).ConfigureAwait(false);
                return null;
            };

            Task<AgentTurnSummary>[] turns = threads
                .Select(thread => RunTurnAsync(runtime, project, thread.Id, provider, "Concurrent", []))
                .ToArray();
            await allStarted.Task.WaitAsync(TestLimits.Hang);
            Assert.That(bridge.OpenCount, Is.EqualTo(threads.Count));
            release.TrySetResult();
            AgentTurnSummary[] summaries = await Task.WhenAll(turns).WaitAsync(TestLimits.Hang);
            Assert.Multiple(() =>
            {
                Assert.That(summaries.Select(summary => summary.Status), Is.All.EqualTo(AgentTurnStatus.Completed));
                Assert.That(bridge.OpenCount, Is.EqualTo(3));
                Assert.That(bridge.ClosedSnapshot().Distinct().Count(), Is.EqualTo(threads.Count - 3));
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ARunTurnSentWhileAnIdleSessionClosesWaitsForTheClose()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-idle-wait-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var threads = new List<AgentThreadMetadata>();
            for (int i = 0; i < 4; i++)
                threads.Add(await runtime.CreateThreadAsync(project, provider, $"Thread {i}", AgentPermissionMode.FullAccess));
            for (int i = 0; i < 3; i++)
                await RunTurnAsync(runtime, project, threads[i].Id, provider, "Idle", []);

            var closeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.OnCloseAsync = async (threadId, ct) =>
            {
                if (threadId != threads[0].Id)
                    return;
                closeStarted.TrySetResult();
                await releaseClose.Task.WaitAsync(ct).ConfigureAwait(false);
            };
            var triggerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseTrigger = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.OnRunTurnAsync = async (request, _, ct) =>
            {
                if (request.ThreadId != threads[3].Id)
                    return null;
                triggerStarted.TrySetResult();
                await releaseTrigger.Task.WaitAsync(ct).ConfigureAwait(false);
                return null;
            };

            Task<AgentTurnSummary> trigger = RunTurnAsync(runtime, project, threads[3].Id, provider, "Trigger", []);
            await closeStarted.Task.WaitAsync(TestLimits.Hang);
            Task<AgentTurnSummary> waiting = RunTurnAsync(runtime, project, threads[0].Id, provider, "After close", []);
            Assert.That(waiting.IsCompleted, Is.False, "the turn waits for the automatic close");
            releaseClose.TrySetResult();
            Assert.That((await waiting.WaitAsync(TestLimits.Hang)).Status, Is.EqualTo(AgentTurnStatus.Completed));
            releaseTrigger.TrySetResult();
            Assert.That((await trigger.WaitAsync(TestLimits.Hang)).Status, Is.EqualTo(AgentTurnStatus.Completed));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task TwoConcurrentTurnsDuringAnAutomaticCloseLetExactlyOneRun()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-idle-race-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var threads = new List<AgentThreadMetadata>();
            for (int i = 0; i < 4; i++)
                threads.Add(await runtime.CreateThreadAsync(project, provider, $"Thread {i}", AgentPermissionMode.FullAccess));
            for (int i = 0; i < 3; i++)
                await RunTurnAsync(runtime, project, threads[i].Id, provider, "Idle", []);

            var closeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.OnCloseAsync = async (threadId, ct) =>
            {
                if (threadId != threads[0].Id)
                    return;
                closeStarted.TrySetResult();
                await releaseClose.Task.WaitAsync(ct).ConfigureAwait(false);
            };
            var winnerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseWinner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var triggerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseTrigger = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.OnRunTurnAsync = async (request, _, ct) =>
            {
                if (request.ThreadId == threads[3].Id)
                {
                    triggerStarted.TrySetResult();
                    await releaseTrigger.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                else if (request.ThreadId == threads[0].Id)
                {
                    winnerStarted.TrySetResult();
                    await releaseWinner.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                return null;
            };

            Task<AgentTurnSummary> trigger = RunTurnAsync(runtime, project, threads[3].Id, provider, "Trigger", []);
            await closeStarted.Task.WaitAsync(TestLimits.Hang);
            Task<AgentTurnSummary> first = RunTurnAsync(runtime, project, threads[0].Id, provider, "First", []);
            Task<AgentTurnSummary> second = RunTurnAsync(runtime, project, threads[0].Id, provider, "Second", []);
            Assert.Multiple(() =>
            {
                Assert.That(first.IsCompleted, Is.False, "the first turn waits for the automatic close");
                Assert.That(second.IsCompleted, Is.False, "the second turn waits for the automatic close");
            });

            releaseClose.TrySetResult();
            await winnerStarted.Task.WaitAsync(TestLimits.Hang);
            Task<AgentTurnSummary> completed = await Task.WhenAny(first, second).WaitAsync(TestLimits.Hang);
            Task<AgentTurnSummary> winner = completed == first ? second : first;
            Task<AgentTurnSummary> loser = completed;
            InvalidOperationException? error = null;
            try
            {
                loser.GetAwaiter().GetResult();
            }
            catch (InvalidOperationException ex)
            {
                error = ex;
            }
            Assert.Multiple(() =>
            {
                Assert.That(winner.IsCompleted, Is.False, "the winning turn runs while the other is rejected");
                Assert.That(loser.IsFaulted, Is.True);
                Assert.That(error, Is.Not.Null);
                Assert.That(error!.Message, Is.EqualTo("This agent thread is already busy."));
            });

            releaseWinner.TrySetResult();
            Assert.That((await winner.WaitAsync(TestLimits.Hang)).Status, Is.EqualTo(AgentTurnStatus.Completed));
            releaseTrigger.TrySetResult();
            Assert.That((await trigger.WaitAsync(TestLimits.Hang)).Status, Is.EqualTo(AgentTurnStatus.Completed));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ARunTurnSentDuringARealTurnIsRejectedImmediately()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-turn-busy-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await runtime.CreateThreadAsync(project, provider, "Thread", AgentPermissionMode.FullAccess);

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.OnRunTurnAsync = async (request, _, ct) =>
            {
                if (request.ThreadId != thread.Id)
                    return null;
                started.TrySetResult();
                await release.Task.WaitAsync(ct).ConfigureAwait(false);
                return null;
            };

            Task<AgentTurnSummary> running = RunTurnAsync(runtime, project, thread.Id, provider, "First", []);
            await started.Task.WaitAsync(TestLimits.Hang);
            Task<AgentTurnSummary> rejected = RunTurnAsync(runtime, project, thread.Id, provider, "Second", []);
            var error = Assert.Throws<InvalidOperationException>(() => rejected.GetAwaiter().GetResult());
            Assert.That(error!.Message, Is.EqualTo("This agent thread is already busy."));

            release.TrySetResult();
            Assert.That((await running.WaitAsync(TestLimits.Hang)).Status, Is.EqualTo(AgentTurnStatus.Completed));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestCase(AgentPermissionDecision.AllowAlways)]
    [TestCase(AgentPermissionDecision.RejectAlways)]
    public async Task RememberedPermissionRespectsCurrentOptions(AgentPermissionDecision stored)
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-policy-");
        try
        {
            var bridge = new PermissionBridge();
            await using var manager = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await manager.CreateThreadAsync(project, provider, "Thread", AgentPermissionMode.Auto);
            int prompts = 0;
            var callbacks = s_callbacks with
            {
                Permission = (_, _) => Task.FromResult(++prompts == 1 ? stored : AgentPermissionDecision.AllowOnce)
            };
            var decisions = new List<AgentPermissionDecision>();
            bridge.OnRunTurnAsync = async (request, _, ct) =>
            {
                foreach (var options in new AgentPermissionOption[]?[]
                {
                    null, null, [new(AgentPermissionDecision.AllowOnce, "Once")], [],
                    [new(AgentPermissionDecision.AllowAlways, "Always")]
                })
                {
                    decisions.Add(await bridge.PermissionHandler!(new AgentPermissionRequest(
                        Guid.NewGuid().ToString(), request.ThreadId, request.TurnId, "write", "beutl", Options: options), ct));
                }
                return new AgentTurnSummary(request.TurnId, AgentTurnStatus.Completed);
            };
            await RunTurnAsync(manager, project, thread.Id, provider, "Edit", [], callbacks);
            var restricted = stored == AgentPermissionDecision.AllowAlways ? AgentPermissionDecision.AllowOnce : stored;
            Assert.That(decisions, Is.EqualTo(new[] { stored, stored, restricted, restricted, stored }));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Test]
    public async Task PermissionModesRouteSupervisedAndFullAccess()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-policy-");
        try
        {
            var bridge = new PermissionBridge();
            var store = new AgentThreadStore(directory.FullName);
            await using var manager = new AgentRuntimeManager(bridge, store);
            var seen = new List<string>();
            var callbacks = s_callbacks with
            {
                Permission = (request, _) =>
                {
                    seen.Add(request.ToolName);
                    return Task.FromResult(AgentPermissionDecision.RejectOnce);
                }
            };
            var descriptor = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await manager.CreateThreadAsync(project, descriptor, "Thread", AgentPermissionMode.Supervised);

            await RunTurnAsync(manager, project, thread.Id, descriptor, "Edit the timeline", [new StdioMcpServerSpec("beutl", "beutl-mcp")], callbacks);
            Assert.Multiple(() =>
            {
                Assert.That(bridge.Decisions, Is.EqualTo(new[]
                {
                    AgentPermissionDecision.RejectOnce, AgentPermissionDecision.RejectOnce, AgentPermissionDecision.RejectOnce
                }));
                Assert.That(seen, Is.EqualTo(new[] { "Beutl write", "External write", "mcp__beutl__lookalike" }));
            });
            Assert.That((await store.GetAsync(project, thread.Id))!.ExternalSessionId, Is.EqualTo("saved-id"));
            Assert.That((await manager.LoadTimelineAsync(project, thread.Id)).Last(), Is.TypeOf<AgentTurnCompleted>());

            seen.Clear();
            await manager.SetPermissionModeAsync(project, thread.Id, AgentPermissionMode.FullAccess);
            await RunTurnAsync(manager, project, thread.Id, descriptor, "Run from prior session", [], callbacks);
            Assert.Multiple(() =>
            {
                Assert.That(bridge.LastOpen!.ExternalSessionId, Is.EqualTo("saved-id"));
                Assert.That(seen, Is.Empty);
                Assert.That(bridge.Decisions, Has.All.EqualTo(AgentPermissionDecision.AllowOnce));
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task OthersSeeWhichThreadsRunAndWhichWaitForTheUser()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-activity-");
        try
        {
            var bridge = new PermissionBridge();
            await using var manager = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var descriptor = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var listed = new System.Collections.Concurrent.ConcurrentQueue<string>();
            manager.ThreadsChanged += listed.Enqueue;
            var thread = await manager.CreateThreadAsync(project, descriptor, "Thread", AgentPermissionMode.Supervised);
            Assert.That(listed, Is.Not.Empty, "a new thread changes the project's list");

            var changes = new System.Collections.Concurrent.ConcurrentQueue<(string Project, Guid Thread, bool Running, bool Waiting)>();
            manager.ThreadActivityChanged += (path, id) =>
            {
                var active = manager.GetActiveThreads().SingleOrDefault(activity => activity.ThreadId == id);
                changes.Enqueue((path, id, active is not null, active?.IsWaitingForUser ?? false));
            };
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource<AgentPermissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callbacks = s_callbacks with
            {
                Permission = (_, _) =>
                {
                    asked.TrySetResult();
                    return answer.Task;
                }
            };

            Task<AgentTurnSummary> turn = RunTurnAsync(manager, project, thread.Id, descriptor, "Edit", [], callbacks);
            await asked.Task.WaitAsync(TestLimits.Hang);
            var waiting = manager.GetActiveThreads().Single();
            Assert.Multiple(() =>
            {
                Assert.That(waiting.ThreadId, Is.EqualTo(thread.Id));
                Assert.That(waiting.IsWaitingForUser, Is.True);
                Assert.That(waiting.ProjectPath, Is.EqualTo(Path.GetFullPath(project)));
            });

            answer.SetResult(AgentPermissionDecision.AllowOnce);
            await turn.WaitAsync(TestLimits.Hang);
            Assert.That(manager.GetActiveThreads(), Is.Empty);
            var seen = changes.ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(seen[0], Is.EqualTo((Path.GetFullPath(project), thread.Id, true, false)), "the turn starts");
                Assert.That(seen[1], Is.EqualTo((Path.GetFullPath(project), thread.Id, true, true)), "it asks the user");
                Assert.That(seen[^1], Is.EqualTo((Path.GetFullPath(project), thread.Id, false, false)), "it ends");
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AnObserverSeesATurnItDidNotStartWithoutGapsOrRepeats()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-observe-");
        try
        {
            var bridge = new PermissionBridge();
            var store = new AgentThreadStore(directory.FullName);
            await using var manager = new AgentRuntimeManager(bridge, store);
            var descriptor = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await manager.CreateThreadAsync(project, descriptor, "Thread", AgentPermissionMode.Supervised);
            await RunTurnAsync(manager, project, thread.Id, descriptor, "Earlier turn", []);

            var early = new System.Collections.Concurrent.ConcurrentQueue<AgentTimelineEvent>();
            using var before = await manager.ObserveThreadAsync(project, thread.Id, early.Enqueue);
            var late = new System.Collections.Concurrent.ConcurrentQueue<AgentTimelineEvent>();
            AgentThreadObservation? during = null;
            var callbacks = s_callbacks with
            {
                // Begins watching in the middle of the turn, while it waits for the user.
                Permission = async (_, _) =>
                {
                    during ??= await manager.ObserveThreadAsync(project, thread.Id, late.Enqueue);
                    return AgentPermissionDecision.RejectOnce;
                }
            };

            await RunTurnAsync(manager, project, thread.Id, descriptor, "Watched turn", [], callbacks);
            var stored = await manager.LoadTimelineAsync(project, thread.Id);
            using (during)
            {
                Assert.Multiple(() =>
                {
                    Assert.That(before.Stored.Concat(early), Is.EqualTo(stored), "from before the turn");
                    Assert.That(during!.Stored.Concat(late), Is.EqualTo(stored), "from the middle of the turn");
                    Assert.That(late, Is.Not.Empty);
                    Assert.That(early.Last(), Is.TypeOf<AgentTurnCompleted>());
                });
            }

            before.Dispose();
            int seen = early.Count;
            await RunTurnAsync(manager, project, thread.Id, descriptor, "Unwatched turn", []);
            Assert.That(early, Has.Count.EqualTo(seen), "a disposed observation gets nothing more");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AnObserverGetsBackgroundWorkAndPredictionAndTheirPresentState()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-observe-background-");
        try
        {
            var bridge = new PermissionBridge();
            var store = new AgentThreadStore(directory.FullName);
            await using var manager = new AgentRuntimeManager(bridge, store);
            var descriptor = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await manager.CreateThreadAsync(project, descriptor, "Render", AgentPermissionMode.Supervised);
            bridge.OnRunTurn = (request, emit) =>
            {
                emit(new AgentTurnStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow));
                emit(new AgentTurnCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow));
                return new AgentTurnSummary(request.TurnId, AgentTurnStatus.Completed);
            };
            var turn = await RunTurnAsync(manager, project, thread.Id, descriptor, "First", []);
            Task SettleAsync() => manager.RecordNoticeAsync(project, new AgentErrorNotice(thread.Id, null, DateTimeOffset.UtcNow, "Settled"));

            var before = new ConcurrentQueue<AgentTimelineEvent>();
            using var first = await manager.ObserveThreadAsync(project, thread.Id, before.Enqueue);
            var call = new AgentBackgroundCall(turn.TurnId, "render");
            bridge.Emit(Work(thread.Id, [call], waitsForTurn: true));
            bridge.Emit(new AgentNextMessagePredicted(thread.Id, turn.TurnId, DateTimeOffset.UtcNow, "Play it"));
            bridge.Emit(Work(thread.Id, [call], waitsForTurn: false));
            await SettleAsync();
            AgentTimelineEvent[] beforeStart = [.. before.Where(entry => entry is AgentBackgroundWorkChanged or AgentNextMessagePredicted)];
            Assert.Multiple(() =>
            {
                Assert.That(beforeStart.Select(entry => entry.GetType()), Is.EqualTo(new[]
                {
                    typeof(AgentBackgroundWorkChanged), typeof(AgentNextMessagePredicted), typeof(AgentBackgroundWorkChanged)
                }));
                Assert.That(((AgentBackgroundWorkChanged)beforeStart[0]).WaitsForTurn, Is.True);
                Assert.That(((AgentNextMessagePredicted)beforeStart[1]).Text, Is.EqualTo("Play it"));
            });

            var later = new ConcurrentQueue<AgentTimelineEvent>();
            using var second = await manager.ObserveThreadAsync(project, thread.Id, later.Enqueue);
            var laterStart = later.ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(laterStart.Select(entry => entry.GetType()), Is.EqualTo(new[]
                {
                    typeof(AgentBackgroundWorkChanged), typeof(AgentNextMessagePredicted)
                }), "the present state first");
                Assert.That(((AgentBackgroundWorkChanged)laterStart[0]).Running, Is.EqualTo(new[] { call }));
                Assert.That(((AgentNextMessagePredicted)laterStart[1]).Text, Is.EqualTo("Play it"));
                Assert.That(second.Stored.Where(entry => entry is AgentBackgroundWorkChanged or AgentNextMessagePredicted), Is.Empty);
            });

            bridge.Emit(Work(thread.Id, []));
            await SettleAsync();
            var afterEnd = new ConcurrentQueue<AgentTimelineEvent>();
            using var third = await manager.ObserveThreadAsync(project, thread.Id, afterEnd.Enqueue);
            Assert.Multiple(() =>
            {
                Assert.That(afterEnd.Select(entry => entry.GetType()), Is.EqualTo(new[] { typeof(AgentNextMessagePredicted) }),
                    "work that is over is not told");
                Assert.That(((AgentNextMessagePredicted)afterEnd.Single()).Text, Is.EqualTo("Play it"));
            });

            int laterCount = later.Count, thirdCount = afterEnd.Count;
            bridge.Emit(Work(thread.Id, [call], waitsForTurn: false));
            bridge.Emit(new AgentNextMessagePredicted(thread.Id, turn.TurnId, DateTimeOffset.UtcNow, "Again"));
            await SettleAsync();
            AgentTimelineEvent[] laterLive = [.. later.Skip(laterCount).Where(entry => entry is AgentBackgroundWorkChanged or AgentNextMessagePredicted)];
            AgentTimelineEvent[] thirdLive = [.. afterEnd.Skip(thirdCount).Where(entry => entry is AgentBackgroundWorkChanged or AgentNextMessagePredicted)];
            Assert.Multiple(() =>
            {
                var stored = manager.LoadTimelineAsync(project, thread.Id).GetAwaiter().GetResult();
                var onDisk = store.ReadTimelineAsync(project, thread.Id).GetAwaiter().GetResult();
                Assert.That(laterLive.Select(entry => entry.GetType()), Is.EqualTo(new[]
                {
                    typeof(AgentBackgroundWorkChanged), typeof(AgentNextMessagePredicted)
                }), "two observers at once, in order");
                Assert.That(thirdLive.Select(entry => entry.GetType()), Is.EqualTo(laterLive.Select(entry => entry.GetType())));
                Assert.That(((AgentNextMessagePredicted)laterLive[1]).Text, Is.EqualTo("Again"));
                Assert.That(((AgentNextMessagePredicted)thirdLive[1]).Text, Is.EqualTo("Again"));
                Assert.That(stored.Concat(onDisk).OfType<AgentBackgroundWorkChanged>(), Is.Empty, "neither is stored");
                Assert.That(stored.Concat(onDisk).OfType<AgentNextMessagePredicted>(), Is.Empty);
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task APredictionAfterTheNextTurnBeganIsToldToNobody()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-observe-prediction-late-");
        try
        {
            var bridge = new PermissionBridge();
            await using var manager = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var descriptor = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await manager.CreateThreadAsync(project, descriptor, "Render", AgentPermissionMode.Supervised);
            bridge.OnRunTurn = (request, emit) =>
            {
                emit(new AgentTurnStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow));
                emit(new AgentTurnCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow));
                return new AgentTurnSummary(request.TurnId, AgentTurnStatus.Completed);
            };
            var first = await RunTurnAsync(manager, project, thread.Id, descriptor, "First", []);
            Task SettleAsync() => manager.RecordNoticeAsync(project, new AgentErrorNotice(thread.Id, null, DateTimeOffset.UtcNow, "Settled"));
            var seen = new ConcurrentQueue<AgentTimelineEvent>();
            using var observation = await manager.ObserveThreadAsync(project, thread.Id, seen.Enqueue);
            bridge.Emit(new AgentNextMessagePredicted(thread.Id, first.TurnId, DateTimeOffset.UtcNow, "Before"));
            await SettleAsync();

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.OnRunTurnAsync = async (request, emit, cancellationToken) =>
            {
                emit(new AgentTurnStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow));
                started.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
                emit(new AgentTurnCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow));
                return new AgentTurnSummary(request.TurnId, AgentTurnStatus.Completed);
            };
            Task<AgentTurnSummary> second = RunTurnAsync(manager, project, thread.Id, descriptor, "Second", []);
            await started.Task.WaitAsync(TestLimits.Hang);
            await SettleAsync();
            bridge.Emit(new AgentNextMessagePredicted(thread.Id, first.TurnId, DateTimeOffset.UtcNow, "Late"));
            await SettleAsync();

            Assert.Multiple(() =>
            {
                Assert.That(seen.OfType<AgentNextMessagePredicted>().Select(prediction => prediction.Text),
                    Is.EqualTo(new[] { "Before" }), "told to nobody");
                Assert.That(manager.GetPredictedMessage(thread.Id), Is.Null);
            });
            release.SetResult();
            await second.WaitAsync(TestLimits.Hang);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AnObserverThatFailsStopsNeitherTheTurnNorTheOtherObservers()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-observe-failing-");
        try
        {
            var bridge = new PermissionBridge();
            // Disposed only at the end of a test that passes: a runtime that has stopped handling events never finishes disposing.
            var manager = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var descriptor = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await manager.CreateThreadAsync(project, descriptor, "Render", AgentPermissionMode.Supervised);
            bridge.OnRunTurn = (request, emit) =>
            {
                emit(new AgentTurnStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow));
                emit(Work(request.ThreadId, [new AgentBackgroundCall(request.TurnId, "render")]));
                emit(new AgentTurnCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow));
                emit(new AgentNextMessagePredicted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "Play it"));
                return new AgentTurnSummary(request.TurnId, AgentTurnStatus.Completed);
            };
            static void Fail(AgentTimelineEvent entry) => throw new InvalidOperationException("This observer fails.");
            var seen = new ConcurrentQueue<AgentTimelineEvent>();
            // The one that fails is told first.
            using var failing = await manager.ObserveThreadAsync(project, thread.Id, Fail);
            using var healthy = await manager.ObserveThreadAsync(project, thread.Id, seen.Enqueue);

            var turn = await RunTurnAsync(manager, project, thread.Id, descriptor, "First", []).WaitAsync(TestLimits.Hang);
            await manager.RecordNoticeAsync(project, new AgentErrorNotice(thread.Id, null, DateTimeOffset.UtcNow, "Settled"))
                .WaitAsync(TestLimits.Hang);
            // One that fails while it is told what goes on already watches all the same.
            using var late = await manager.ObserveThreadAsync(project, thread.Id, Fail).WaitAsync(TestLimits.Hang);

            Assert.Multiple(() =>
            {
                Assert.That(turn.Status, Is.EqualTo(AgentTurnStatus.Completed));
                Assert.That(late.Stored.OfType<AgentTurnCompleted>(), Is.Not.Empty);
                Assert.That(seen.Where(entry => entry is not (AgentBackgroundWorkChanged or AgentNextMessagePredicted)).Select(entry => entry.GetType()),
                    Is.EqualTo(late.Stored.Select(entry => entry.GetType())), "Everything that was stored is told.");
                Assert.That(seen.Count(entry => entry is AgentBackgroundWorkChanged or AgentNextMessagePredicted), Is.EqualTo(2));
            });
            await manager.DisposeAsync().AsTask().WaitAsync(TestLimits.Hang);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AnObserverSeesARewindAndTheRetryTurnsEventsInOrder()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-rewind-observe-");
        try
        {
            var bridge = new PermissionBridge();
            await using var manager = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var descriptor = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await manager.CreateThreadAsync(project, descriptor, "Thread", AgentPermissionMode.Supervised);
            var first = await RunTurnAsync(manager, project, thread.Id, descriptor, "First", []);
            var second = await RunTurnAsync(manager, project, thread.Id, descriptor, "Second", []);

            var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var rewinds = new System.Collections.Concurrent.ConcurrentQueue<AgentThreadRewound>();
            using var observation = await manager.ObserveThreadAsync(project, thread.Id,
                entry => seen.Enqueue($"event:{entry.TurnId}:{entry.GetType().Name}"),
                rewound =>
                {
                    rewinds.Enqueue(rewound);
                    seen.Enqueue($"rewound:{rewound.ThreadId}:{rewound.RewoundTurnId}:{rewound.ThroughTurnId}");
                });
            await manager.RewindTurnAsync(project, thread.Id, second.TurnId);
            var retry = await RunTurnAsync(manager, project, thread.Id, descriptor, "Retry", []);

            var ordered = seen.ToArray();
            int rewindAt = Array.IndexOf(ordered, $"rewound:{thread.Id}:{second.TurnId}:{first.TurnId}");
            int retryAt = Array.IndexOf(ordered, $"event:{retry.TurnId}:AgentTurnStarted");
            Assert.Multiple(() =>
            {
                Assert.That(rewinds.ToArray(), Is.EqualTo(new[]
                {
                    new AgentThreadRewound(thread.Id, second.TurnId, first.TurnId)
                }));
                Assert.That(rewindAt, Is.Zero, "the rewind arrives before the retry turn's events");
                Assert.That(retryAt, Is.GreaterThan(rewindAt));
                Assert.That(ordered.Skip(retryAt).All(item => item.StartsWith($"event:{retry.TurnId}:", StringComparison.Ordinal)),
                    Is.True);
                Assert.That(ordered[^1], Is.EqualTo($"event:{retry.TurnId}:AgentTurnCompleted"));
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ARewindOfTheFirstTurnLeavesNoTurnToKeep()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-rewind-first-");
        try
        {
            var bridge = new PermissionBridge();
            await using var manager = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var descriptor = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await manager.CreateThreadAsync(project, descriptor, "Thread", AgentPermissionMode.Supervised);
            var first = await RunTurnAsync(manager, project, thread.Id, descriptor, "First", []);

            var rewinds = new System.Collections.Concurrent.ConcurrentQueue<AgentThreadRewound>();
            using var observation = await manager.ObserveThreadAsync(project, thread.Id, _ => { }, rewinds.Enqueue);
            await manager.RewindTurnAsync(project, thread.Id, first.TurnId);

            Assert.That(rewinds.ToArray(), Is.EqualTo(new[]
            {
                new AgentThreadRewound(thread.Id, first.TurnId, null)
            }));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AFailedRewindNotifiesNoObserver()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-rewind-failed-");
        try
        {
            var bridge = new PermissionBridge();
            await using var manager = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var descriptor = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await manager.CreateThreadAsync(project, descriptor, "Thread", AgentPermissionMode.Supervised);
            await RunTurnAsync(manager, project, thread.Id, descriptor, "First", []);

            var rewinds = new System.Collections.Concurrent.ConcurrentQueue<AgentThreadRewound>();
            using var observation = await manager.ObserveThreadAsync(project, thread.Id, _ => { }, rewinds.Enqueue);
            await Assert.ThatAsync(() => manager.RewindTurnAsync(project, thread.Id, Guid.NewGuid()),
                Throws.TypeOf<KeyNotFoundException>());

            Assert.That(rewinds, Is.Empty);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ADisposedObserverReceivesNoRewind()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-rewind-disposed-");
        try
        {
            var bridge = new PermissionBridge();
            await using var manager = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var descriptor = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await manager.CreateThreadAsync(project, descriptor, "Thread", AgentPermissionMode.Supervised);
            var first = await RunTurnAsync(manager, project, thread.Id, descriptor, "First", []);

            var rewinds = new System.Collections.Concurrent.ConcurrentQueue<AgentThreadRewound>();
            var observation = await manager.ObserveThreadAsync(project, thread.Id, _ => { }, rewinds.Enqueue);
            observation.Dispose();
            await manager.RewindTurnAsync(project, thread.Id, first.TurnId);

            Assert.That(rewinds, Is.Empty);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AnObserverRegisteredAfterARewindSeesOnlyTheRemainingStoredEvents()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-rewind-late-");
        try
        {
            var bridge = new PermissionBridge();
            await using var manager = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var descriptor = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await manager.CreateThreadAsync(project, descriptor, "Thread", AgentPermissionMode.Supervised);
            var first = await RunTurnAsync(manager, project, thread.Id, descriptor, "First", []);
            var second = await RunTurnAsync(manager, project, thread.Id, descriptor, "Second", []);
            var rewound = await manager.RewindTurnAsync(project, thread.Id, second.TurnId);

            var live = new System.Collections.Concurrent.ConcurrentQueue<AgentTimelineEvent>();
            var rewinds = new System.Collections.Concurrent.ConcurrentQueue<AgentThreadRewound>();
            using var observation = await manager.ObserveThreadAsync(project, thread.Id, live.Enqueue, rewinds.Enqueue);
            var retry = await RunTurnAsync(manager, project, thread.Id, descriptor, "Retry", []);

            Assert.Multiple(() =>
            {
                Assert.That(observation.Stored.Select(entry => entry.GetType()),
                    Is.EqualTo(rewound.Timeline.Select(entry => entry.GetType())));
                Assert.That(observation.Stored.OfType<AgentUserMessage>().Select(entry => entry.Text),
                    Is.EqualTo(new[] { "First" }));
                Assert.That(observation.Stored.Select(entry => entry.TurnId).OfType<Guid>().Distinct(),
                    Is.EqualTo(new[] { first.TurnId }));
                Assert.That(rewinds, Is.Empty, "the rewind happened before the observation began");
                Assert.That(live, Is.Not.Empty);
                Assert.That(live.All(entry => entry.TurnId is null || entry.TurnId == retry.TurnId), Is.True);
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AnObserverStartingAsACompactionIsSavedGetsItsEndOnce()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-observe-compaction-");
        try
        {
            var bridge = new PermissionBridge();
            var store = new AgentThreadStore(directory.FullName);
            await using var manager = new AgentRuntimeManager(bridge, store);
            var descriptor = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var thread = await manager.CreateThreadAsync(project, descriptor, "Thread", AgentPermissionMode.Supervised);
            await RunTurnAsync(manager, project, thread.Id, descriptor, "Earlier turn", []);

            var live = new System.Collections.Concurrent.ConcurrentQueue<AgentTimelineEvent>();
            Task<AgentThreadObservation>? observing = null;
            // Begins watching just after the compaction's end is saved, before it is announced.
            store.ThreadsChanged += _ =>
            {
                if (observing is not null)
                    return;
                var saved = store.ReadTimelineAsync(project, thread.Id).GetAwaiter().GetResult();
                if (!saved.OfType<AgentCompactionCompleted>().Any())
                    return;
                observing = manager.ObserveThreadAsync(project, thread.Id, live.Enqueue);
                // short wait: it ends at once when nothing holds it back; held behind the save, it begins after it.
                ((Task)observing).Wait(TimeSpan.FromSeconds(2));
            };

            await manager.CompactContextAsync(project, thread.Id, descriptor, [], s_callbacks);
            Assert.That(observing, Is.Not.Null);
            using var observation = await observing!.WaitAsync(TestLimits.Hang);
            Assert.That(observation.Stored.Concat(live).OfType<AgentCompactionCompleted>().Count(), Is.EqualTo(1));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task AnIdleThreadMovesToAnotherPathOfItsProjectButNotDuringATurn()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-moved-");
        try
        {
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            var provider = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "Opening", "Opening.bep");
            string moved = Path.Combine(directory.FullName, "Renamed", "Opening.bep");
            Guid projectId = Guid.NewGuid();
            AgentThreadStoreTests.WriteProjectFile(project, projectId);
            AgentThreadStoreTests.WriteProjectFile(moved, projectId);
            var thread = await runtime.CreateThreadAsync(project, provider, "Opening", AgentPermissionMode.Supervised);
            await RunTurnAsync(runtime, project, thread.Id, provider, "Trim the intro", []);

            await RunTurnAsync(runtime, moved, thread.Id, provider, "Trim the outro", []);
            Assert.Multiple(() =>
            {
                Assert.That(bridge.Closed, Is.EqualTo(new[] { thread.Id }));
                Assert.That(bridge.LastOpen!.WorkingDirectory, Is.EqualTo(Path.GetDirectoryName(moved)));
            });

            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource<AgentPermissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
            var waiting = s_callbacks with
            {
                Permission = (_, _) =>
                {
                    asked.TrySetResult();
                    return answer.Task;
                }
            };
            var running = RunTurnAsync(runtime, moved, thread.Id, provider, "Fade the title", [], waiting);
            await asked.Task.WaitAsync(TestLimits.Hang);
            await Assert.ThatAsync(() => runtime.SetModelAsync(project, thread.Id, "other", null).WaitAsync(TestLimits.Hang),
                Throws.InstanceOf<InvalidOperationException>());
            answer.SetResult(AgentPermissionDecision.RejectOnce);
            Assert.That((await running).Status, Is.EqualTo(AgentTurnStatus.Completed));
            Assert.That(bridge.Closed, Has.Count.EqualTo(1));

            await RunTurnAsync(runtime, project, thread.Id, provider, "Back at the first path", []);
            var sent = (await runtime.LoadTimelineAsync(project, thread.Id)).OfType<AgentUserMessage>().Select(message => message.Text);
            Assert.Multiple(() =>
            {
                Assert.That(bridge.Closed, Is.EqualTo(new[] { thread.Id, thread.Id }));
                Assert.That(bridge.LastOpen!.WorkingDirectory, Is.EqualTo(Path.GetDirectoryName(project)));
                Assert.That(sent, Is.EqualTo(new[] { "Trim the intro", "Trim the outro", "Fade the title", "Back at the first path" }));
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task MissingProviderSessionResetsAndRetriesOnceWithPreviousMessages(bool failDuringOpen)
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-missing-session-");
        try
        {
            var bridge = new PermissionBridge();
            var store = new AgentThreadStore(directory.FullName);
            await using var runtime = new AgentRuntimeManager(bridge, store);
            var provider = (failDuringOpen ? AgentProviderDescriptor.Codex : AgentProviderDescriptor.ClaudeCode) with
            {
                Command = Environment.ProcessPath!
            };
            string project = Path.Combine(directory.FullName, "Opening.bep");
            var thread = await runtime.CreateThreadAsync(project, provider, "Opening", AgentPermissionMode.FullAccess);

            await RunTurnAsync(runtime, project, thread.Id, provider, "First prompt", []);
            Assert.That((await store.GetAsync(project, thread.Id))!.ExternalSessionId, Is.EqualTo("saved-id"));

            int openAttempts = 0;
            int turnAttempts = 0;
            bridge.OnOpen = request =>
            {
                openAttempts++;
                if (failDuringOpen && request.ExternalSessionId == "saved-id")
                    throw new AgentRpcException(-32603, "no rollout found for thread id saved-id");
                return null;
            };
            bridge.OnRunTurn = (request, emit) =>
            {
                turnAttempts++;
                if (!failDuringOpen && bridge.LastOpen?.ExternalSessionId == "saved-id")
                {
                    emit(new AgentTurnStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow));
                    emit(new AgentUserMessage(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, request.Text));
                    const string error = "Claude Code process exited with code 1\nNo conversation found with session ID: saved-id";
                    emit(new AgentTurnFailed(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, error));
                    return new AgentTurnSummary(request.TurnId, AgentTurnStatus.Failed, error);
                }
                return null;
            };
            bridge.NextSessionId = "fresh-session-id";

            var observed = new List<AgentTimelineEvent>();
            var callbacks = s_callbacks with { Timeline = observed.Add };
            var summary = await RunTurnAsync(runtime, project, thread.Id, provider, "Second prompt", [], callbacks);

            var timeline = await runtime.LoadTimelineAsync(project, thread.Id);
            var userMessages = timeline.OfType<AgentUserMessage>().Select(m => m.Text).ToArray();
            var notices = timeline.OfType<AgentErrorNotice>().ToArray();
            var failures = timeline.OfType<AgentTurnFailed>().ToArray();

            Assert.Multiple(() =>
            {
                Assert.That(summary.Status, Is.EqualTo(AgentTurnStatus.Completed));
                Assert.That(openAttempts, Is.EqualTo(2));
                Assert.That(turnAttempts, Is.EqualTo(failDuringOpen ? 1 : 2));
                Assert.That(bridge.LastOpen!.ExternalSessionId, Is.Null);
                Assert.That(bridge.LastRequest!.PreviousMessages, Is.Not.Null);
                Assert.That(bridge.LastRequest.PreviousMessages!.Select(m => (m.Role, m.Text)),
                    Is.EqualTo(new[] { ("user", "First prompt") }));
                Assert.That(userMessages, Is.EqualTo(new[] { "First prompt", "Second prompt" }));
                Assert.That(notices, Has.Length.EqualTo(1));
                Assert.That(notices[0].DiagnosticKind, Is.Null);
                Assert.That(failures, Is.Empty);
                Assert.That(observed.OfType<AgentErrorNotice>().Count(), Is.EqualTo(1));
                Assert.That(observed.OfType<AgentTurnFailed>(), Is.Empty);
            });
            Assert.That((await store.GetAsync(project, thread.Id))!.ExternalSessionId, Is.EqualTo("fresh-session-id"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task MissingProviderSessionStopsAfterOneRetry()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-missing-retry-cap-");
        try
        {
            var bridge = new PermissionBridge();
            var store = new AgentThreadStore(directory.FullName);
            await using var runtime = new AgentRuntimeManager(bridge, store);
            var provider = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "Opening.bep");
            var thread = await runtime.CreateThreadAsync(project, provider, "Opening", AgentPermissionMode.FullAccess);
            await RunTurnAsync(runtime, project, thread.Id, provider, "Initial turn", []);

            int openAttempts = 0;
            bridge.OnOpen = _ =>
            {
                openAttempts++;
                throw new AgentRpcException(-32603, "thread not found");
            };

            await Assert.ThatAsync(() => RunTurnAsync(runtime, project, thread.Id, provider, "Retry turn", []),
                Throws.InstanceOf<AgentRpcException>());

            var timeline = await runtime.LoadTimelineAsync(project, thread.Id);
            var finalThread = await store.GetAsync(project, thread.Id);
            Assert.Multiple(() =>
            {
                Assert.That(openAttempts, Is.EqualTo(2));
                Assert.That(timeline.OfType<AgentTurnFailed>().Count(), Is.EqualTo(1));
                Assert.That(finalThread!.ExternalSessionId, Is.Null);
                Assert.That(finalThread.RestorePreviousMessages, Is.True);
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task RunTurnAsync_PreservesAcceptedSteerWhenRecoveringMissingSession()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-steer-recover");
        try
        {
            var bridge = new PermissionBridge();
            var store = new AgentThreadStore(directory.FullName);
            await using var runtime = new AgentRuntimeManager(bridge, store);
            var provider = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "SteerRecover.bep");
            var thread = await runtime.CreateThreadAsync(project, provider, "SteerRecover", AgentPermissionMode.FullAccess);
            await RunTurnAsync(runtime, project, thread.Id, provider, "Initial turn", []);

            var steerAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstAttemptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var turnId = Guid.NewGuid();
            int runAttempts = 0;
            AgentTurnRequest? retriedRequest = null;

            bridge.OnSteer = (steerRequest, emit) =>
            {
                emit(new AgentUserMessage(steerRequest.ThreadId, steerRequest.TurnId, DateTimeOffset.UtcNow, steerRequest.Text));
                steerAccepted.TrySetResult();
                return true;
            };
            bridge.OnRunTurnAsync = async (req, emit, ct) =>
            {
                runAttempts++;
                if (runAttempts == 1)
                {
                    emit(new AgentTurnStarted(req.ThreadId, req.TurnId, DateTimeOffset.UtcNow));
                    emit(new AgentUserMessage(req.ThreadId, req.TurnId, DateTimeOffset.UtcNow, req.Text));
                    firstAttemptStarted.TrySetResult();
                    await steerAccepted.Task.WaitAsync(ct);
                    const string error = "No conversation found with session ID: saved-id";
                    emit(new AgentTurnFailed(req.ThreadId, req.TurnId, DateTimeOffset.UtcNow, error));
                    return new AgentTurnSummary(req.TurnId, AgentTurnStatus.Failed, error);
                }

                retriedRequest = req;
                emit(new AgentTurnStarted(req.ThreadId, req.TurnId, DateTimeOffset.UtcNow));
                emit(new AgentUserMessage(req.ThreadId, req.TurnId, DateTimeOffset.UtcNow, req.Text));
                emit(new AgentSessionStateChanged(req.ThreadId, req.TurnId, DateTimeOffset.UtcNow, AgentSessionState.Open, "fresh-id"));
                emit(new AgentAssistantMessageCompleted(req.ThreadId, req.TurnId, DateTimeOffset.UtcNow, "Followed both instructions."));
                emit(new AgentTurnCompleted(req.ThreadId, req.TurnId, DateTimeOffset.UtcNow));
                return new AgentTurnSummary(req.TurnId, AgentTurnStatus.Completed);
            };

            var originalFile = new AgentAttachedFile(Path.Combine(directory.FullName, "ref.png"), "image/png");
            var originalMention = new AgentContextMention(AgentContextMentionKind.Element, "Title", "el-1");
            var originalContext = new AgentContextSnapshot(
                "inst-1", project, "SteerRecover", "scene-1", "Main", 1920, 1080, 30, 10, 1,
                ["el-1"], [originalFile], [originalMention]);
            var steerContext = new AgentContextSnapshot(
                "inst-1", project, "SteerRecover", "scene-1", "Main", 1920, 1080, 30, 10, 2,
                ["el-2"], [], null);

            Task<AgentTurnSummary> turnTask = runtime.RunTurnAsync(
                project, provider, new AgentTurnRequest(thread.Id, turnId, "Original instruction", originalContext), [], s_callbacks);
            await firstAttemptStarted.Task.WaitAsync(TestLimits.Hang);

            bool steered = await runtime.SteerTurnAsync(new AgentTurnRequest(thread.Id, turnId, "Added steer instruction", steerContext));
            AgentTurnSummary summary = await turnTask.WaitAsync(TestLimits.Hang);

            Assert.Multiple(() =>
            {
                Assert.That(steered, Is.True);
                Assert.That(summary.Status, Is.EqualTo(AgentTurnStatus.Completed));
                Assert.That(runAttempts, Is.EqualTo(2));
                Assert.That(retriedRequest, Is.Not.Null);
                Assert.That(retriedRequest!.Text, Does.Contain("Original instruction"));
                Assert.That(retriedRequest.Text, Does.Contain("Added steer instruction"));
                Assert.That(retriedRequest.Context, Is.Not.Null);
                Assert.That(retriedRequest.Context!.PlayheadSeconds, Is.EqualTo(2));
                Assert.That(retriedRequest.Context.AttachedFiles, Is.EqualTo(new[] { originalFile }));
                Assert.That(retriedRequest.Context.Mentions, Is.EqualTo(new[] { originalMention }));
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task A_steer_with_a_fresh_scene_snapshot_clears_stale_outside_edit_warnings()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-steer-context");
        try
        {
            var bridge = new PermissionBridge();
            var store = new AgentThreadStore(directory.FullName);
            await using var runtime = new AgentRuntimeManager(bridge, store);
            var provider = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "SteerContext.bep");
            var thread = await runtime.CreateThreadAsync(project, provider, "SteerContext", AgentPermissionMode.FullAccess);
            await RunTurnAsync(runtime, project, thread.Id, provider, "Initial turn", []);

            var steerAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstAttemptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var turnId = Guid.NewGuid();
            int runAttempts = 0;
            AgentTurnRequest? retriedRequest = null;

            bridge.OnSteer = (steerRequest, emit) =>
            {
                emit(new AgentUserMessage(steerRequest.ThreadId, steerRequest.TurnId, DateTimeOffset.UtcNow, steerRequest.Text));
                steerAccepted.TrySetResult();
                return true;
            };
            bridge.OnRunTurnAsync = async (req, emit, ct) =>
            {
                runAttempts++;
                if (runAttempts == 1)
                {
                    emit(new AgentTurnStarted(req.ThreadId, req.TurnId, DateTimeOffset.UtcNow));
                    emit(new AgentUserMessage(req.ThreadId, req.TurnId, DateTimeOffset.UtcNow, req.Text));
                    firstAttemptStarted.TrySetResult();
                    await steerAccepted.Task.WaitAsync(ct);
                    const string error = "No conversation found with session ID: saved-id";
                    emit(new AgentTurnFailed(req.ThreadId, req.TurnId, DateTimeOffset.UtcNow, error));
                    return new AgentTurnSummary(req.TurnId, AgentTurnStatus.Failed, error);
                }

                retriedRequest = req;
                emit(new AgentTurnStarted(req.ThreadId, req.TurnId, DateTimeOffset.UtcNow));
                emit(new AgentUserMessage(req.ThreadId, req.TurnId, DateTimeOffset.UtcNow, req.Text));
                emit(new AgentSessionStateChanged(req.ThreadId, req.TurnId, DateTimeOffset.UtcNow, AgentSessionState.Open, "fresh-id"));
                emit(new AgentTurnCompleted(req.ThreadId, req.TurnId, DateTimeOffset.UtcNow));
                return new AgentTurnSummary(req.TurnId, AgentTurnStatus.Completed);
            };

            AgentManualEditSummary[] staleEdits =
                [new AgentManualEditSummary("41", "User retime", "user", ["Element 'Title': Start 0s -> 2s"])];
            var originalContext = new AgentContextSnapshot(
                "inst-1", project, "SteerContext", "scene-1", "Main", 1920, 1080, 30, 10, 1,
                ["el-1"], [], EditsSinceLastTurn: staleEdits, UndoneSelfEditsCount: 1);
            // The steer captured a fresh scene snapshot in which nothing outside changed.
            var steerContext = originalContext with { PlayheadSeconds = 2, EditsSinceLastTurn = null, UndoneSelfEditsCount = null };

            Task<AgentTurnSummary> turnTask = runtime.RunTurnAsync(
                project, provider, new AgentTurnRequest(thread.Id, turnId, "Original instruction", originalContext), [], s_callbacks);
            await firstAttemptStarted.Task.WaitAsync(TestLimits.Hang);

            bool steered = await runtime.SteerTurnAsync(
                new AgentTurnRequest(thread.Id, turnId, "Added steer instruction", steerContext));
            AgentTurnSummary summary = await turnTask.WaitAsync(TestLimits.Hang);

            Assert.Multiple(() =>
            {
                Assert.That(steered, Is.True);
                Assert.That(summary.Status, Is.EqualTo(AgentTurnStatus.Completed));
                Assert.That(runAttempts, Is.EqualTo(2));
                Assert.That(retriedRequest, Is.Not.Null);
                Assert.That(retriedRequest!.Context, Is.Not.Null);
                Assert.That(retriedRequest.Context!.EditsSinceLastTurn, Is.Null,
                    "A fresher scene snapshot that saw no outside edits clears the older warning.");
                Assert.That(retriedRequest.Context.UndoneSelfEditsCount, Is.Null);
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task KnownModelsAreTheOnesLastReportedAndOutliveAnAnswerThatFails()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-models-");
        try
        {
            var provider = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            string project = Path.Combine(directory.FullName, "project.beutl");
            var builtIn = Names(AgentModelCatalog.GetFallback(provider));
            string[] reported = ["GPT-6 Luna"];
            IReadOnlyList<AgentModelDescriptor>? answer = [new("gpt-6-luna", "GPT-6 Luna", "6 Luna", provider.Id, ["low", "high"])];
            var bridge = new PermissionBridge { OnListModels = () => answer ?? throw new IOException("The CLI did not answer.") };

            await using (var earlier = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName)))
            {
                Assert.That(Names(await earlier.GetKnownModelsAsync(provider)), Is.EqualTo(builtIn));
                Assert.That(Names(await earlier.ListModelsAsync(project, provider)), Is.EqualTo(reported));
            }

            answer = null;
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));
            Assert.That(await runtime.ListModelsAsync(project, provider), Is.Null);
            Assert.That(Names(await runtime.GetKnownModelsAsync(provider)), Is.EqualTo(reported));

            answer = [];
            Assert.That(Names(await runtime.ListModelsAsync(project, provider)), Is.EqualTo(builtIn));
            Assert.That(Names(await runtime.GetKnownModelsAsync(provider)), Is.EqualTo(builtIn));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task DiscoveryDoesNotStartTheCliInTheProjectsFolder()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-discovery-");
        try
        {
            string home = directory.CreateSubdirectory("home").FullName;
            string project = Path.Combine(directory.CreateSubdirectory("project").FullName, "project.beutl");
            var provider = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            var bridge = new PermissionBridge();
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(home));

            await runtime.ListModelsAsync(project, provider);
            await runtime.ListComposerSuggestionsAsync(project, provider);

            Assert.That(bridge.DiscoveryFolders, Is.EqualTo(new[] { home, home }), "The project's own settings are left out of it.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ReportedModelsAreReturnedWhenTheyCannotBeStored()
    {
        var directory = Directory.CreateTempSubdirectory("beutl-agent-models-");
        try
        {
            // A file where the folder would be stands for a home that cannot be written.
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "agent-models"), "");
            var provider = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
            var bridge = new PermissionBridge { OnListModels = () => [new("gpt-6-luna", "GPT-6 Luna", "6 Luna", provider.Id, [])] };
            await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(directory.FullName));

            Assert.That(Names(await runtime.ListModelsAsync(Path.Combine(directory.FullName, "project.beutl"), provider)),
                Is.EqualTo(new[] { "GPT-6 Luna" }));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string[]? Names(IReadOnlyList<AgentModelDescriptor>? models) => models?.Select(model => model.DisplayName).ToArray();

    private static readonly AgentTurnCallbacks s_callbacks = new(_ => { },
        (_, _) => Task.FromResult(AgentPermissionDecision.RejectOnce),
        (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));

    private static Task<AgentTurnSummary> RunTurnAsync(AgentRuntimeManager runtime, string project, Guid threadId,
        AgentProviderDescriptor provider, string text, IReadOnlyList<McpServerSpec> mcpServers, AgentTurnCallbacks? callbacks = null)
        => runtime.RunTurnAsync(project, provider, new AgentTurnRequest(threadId, Guid.NewGuid(), text), mcpServers, callbacks ?? s_callbacks);

    private sealed class PermissionBridge : IAgentRuntimeBridge
    {
        private readonly object _sync = new();
        private readonly HashSet<Guid> _open = [];

        public event Action<AgentTimelineEvent>? TimelineEventReceived;

        public event Action? NodeStatusChanged { add { } remove { } }

        public Func<AgentPermissionRequest, CancellationToken, Task<AgentPermissionDecision>>? PermissionHandler { get; set; }
        public Func<AgentUserQuestionRequest, CancellationToken, Task<IReadOnlyDictionary<string, string[]>>>? QuestionHandler { get; set; }
        public bool HasNode { get; set; } = true;
        public RuntimeComponentStatus NodeStatus => RuntimeComponentStatus.Idle;
        public Task PrepareAsync(bool isAskedFor, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public List<AgentPermissionDecision> Decisions { get; } = [];
        public AgentSessionOpenRequest? LastOpen { get; private set; }
        public AgentTurnRequest? LastRequest { get; private set; }
        public List<Guid> Closed { get; } = [];
        public int OpenCount { get { lock (_sync) return _open.Count; } }
        public string NextSessionId { get; set; } = "saved-id";
        public Func<AgentSessionOpenRequest, AgentSessionInfo?>? OnOpen { get; set; }
        public Func<Guid, CancellationToken, Task>? OnCloseAsync { get; set; }
        public Func<AgentTurnRequest, Action<AgentTimelineEvent>, AgentTurnSummary?>? OnRunTurn { get; set; }
        public Func<AgentTurnRequest, Action<AgentTimelineEvent>, CancellationToken, Task<AgentTurnSummary?>>? OnRunTurnAsync { get; set; }
        public Func<AgentTurnRequest, Action<AgentTimelineEvent>, bool>? OnSteer { get; set; }
        public Func<IReadOnlyList<AgentModelDescriptor>>? OnListModels { get; set; }
        public Func<AgentUsageLimitRequest, Task<IReadOnlyList<AgentUsageLimit>>>? OnReadUsageLimitsAsync { get; set; }
        public Func<AgentTextRequest, Task<string>>? OnGenerateTextAsync { get; set; }
        public Func<Guid, Guid, string, AgentBackgroundStopResult>? OnStopTask { get; set; }
        public Func<string?, string?, Task>? OnSetModelAsync { get; set; }
        public int Opened { get; private set; }

        public void Emit(AgentTimelineEvent entry) => TimelineEventReceived?.Invoke(entry);

        public event Action? ConnectionLost;

        public void LoseConnection() => ConnectionLost?.Invoke();

        public Task<AgentSessionInfo> OpenSessionAsync(AgentSessionOpenRequest request, CancellationToken cancellationToken = default)
        {
            LastOpen = request;
            Opened++;
            AgentSessionInfo info = OnOpen?.Invoke(request) is { } custom
                ? custom
                : new AgentSessionInfo(request.ExternalSessionId);
            lock (_sync)
                _open.Add(request.ThreadId);
            return Task.FromResult(info);
        }

        public List<string> DiscoveryFolders { get; } = [];

        public Task<IReadOnlyList<AgentModelDescriptor>> ListModelsAsync(AgentModelListRequest request, CancellationToken cancellationToken = default)
        {
            DiscoveryFolders.Add(request.WorkingDirectory);
            return Task.FromResult(OnListModels?.Invoke() ?? []);
        }

        public Task<IReadOnlyList<AgentComposerSuggestion>> ListComposerSuggestionsAsync(
            AgentComposerSuggestionRequest request, CancellationToken cancellationToken = default)
        {
            DiscoveryFolders.Add(request.WorkingDirectory);
            return Task.FromResult<IReadOnlyList<AgentComposerSuggestion>>([]);
        }

        public Task<IReadOnlyList<AgentUsageLimit>> ReadUsageLimitsAsync(
            AgentUsageLimitRequest request, CancellationToken cancellationToken = default)
            => OnReadUsageLimitsAsync?.Invoke(request) ?? Task.FromResult<IReadOnlyList<AgentUsageLimit>>([]);

        public Task<string> GenerateTextAsync(AgentTextRequest request, CancellationToken cancellationToken = default)
            => OnGenerateTextAsync?.Invoke(request) ?? Task.FromResult("");

        public async Task<AgentTurnSummary> RunTurnAsync(AgentTurnRequest request, CancellationToken cancellationToken = default)
        {
            var (threadId, turnId, text, _) = request;
            LastRequest = request;
            if (OnRunTurnAsync is not null
                && await OnRunTurnAsync(request, entry => TimelineEventReceived?.Invoke(entry), cancellationToken) is { } asyncCustom)
                return asyncCustom;
            if (OnRunTurn?.Invoke(request, entry => TimelineEventReceived?.Invoke(entry)) is { } custom)
                return custom;
            TimelineEventReceived?.Invoke(new AgentTurnStarted(threadId, turnId, DateTimeOffset.UtcNow));
            TimelineEventReceived?.Invoke(new AgentUserMessage(threadId, turnId, DateTimeOffset.UtcNow, text));
            TimelineEventReceived?.Invoke(new AgentSessionStateChanged(threadId, turnId, DateTimeOffset.UtcNow, AgentSessionState.Open, NextSessionId));
            var turnDecisions = new List<AgentPermissionDecision>(3);
            foreach (var (name, server) in new[] { ("Beutl write", "beutl"), ("External write", "beutl-other"), ("mcp__beutl__lookalike", null) })
            {
                turnDecisions.Add(await PermissionHandler!(new AgentPermissionRequest(name, threadId, turnId, name, server), cancellationToken));
            }
            lock (_sync)
            {
                Decisions.Clear();
                Decisions.AddRange(turnDecisions);
            }
            TimelineEventReceived?.Invoke(new AgentTurnUsageUpdated(threadId, turnId, DateTimeOffset.UtcNow, 200, 50, 125, "test-model"));
            TimelineEventReceived?.Invoke(new AgentTurnCompleted(threadId, turnId, DateTimeOffset.UtcNow));
            return new AgentTurnSummary(turnId, AgentTurnStatus.Completed);
        }

        public Task<AgentCompactionResult> CompactContextAsync(Guid threadId, Guid turnId, CancellationToken cancellationToken = default)
            => Task.FromResult(new AgentCompactionResult(AgentCompactionStatus.Unsupported));
        public Task<bool> SteerTurnAsync(AgentTurnRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(OnSteer?.Invoke(request, entry => TimelineEventReceived?.Invoke(entry)) ?? false);
        public Task<AgentBackgroundStopResult> StopBackgroundTaskAsync(
            Guid threadId, Guid turnId, string toolCallId, CancellationToken cancellationToken = default)
            => Task.FromResult(OnStopTask?.Invoke(threadId, turnId, toolCallId) ?? AgentBackgroundStopResult.Unsupported);
        public Task CancelTurnAsync(Guid threadId, Guid turnId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetPermissionModeAsync(Guid threadId, AgentPermissionMode mode, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetModelAsync(Guid threadId, string? model, string? reasoningEffort, CancellationToken cancellationToken = default)
            => OnSetModelAsync?.Invoke(model, reasoningEffort) ?? Task.CompletedTask;
        public async Task CloseSessionAsync(Guid threadId, CancellationToken cancellationToken = default)
        {
            if (OnCloseAsync is { } onClose)
                await onClose(threadId, cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                Closed.Add(threadId);
                _open.Remove(threadId);
            }
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Guid[] ClosedSnapshot() { lock (_sync) return Closed.ToArray(); }
    }
}
