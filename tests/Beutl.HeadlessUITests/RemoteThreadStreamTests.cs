using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Extensibility;
using Beutl.RemoteControl;
using Beutl.Services;

namespace Beutl.HeadlessUITests;

// Agent threads streamed to the phone (#5527).
[TestFixture]
[NonParallelizable] // uses the shared test app configuration
public sealed class RemoteThreadStreamTests
{
    private static readonly TimeSpan s_timeout = RemoteTestPhone.Timeout;
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Path.Combine(Path.GetTempPath(), "beutl-remote-threads", Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [AvaloniaTest]
    public async Task A_session_without_threads_background_gets_neither_event_at_the_start_nor_live()
    {
        await using var harness = await Harness.StartAsync(_directory, threadBatchDelay: TimeSpan.FromHours(1));
        var thread = await harness.CreateThreadAsync();
        harness.Bridge.Script = (request, _) =>
        {
            harness.Bridge.Emit(new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "Done", "m"));
            return Task.CompletedTask;
        };
        await harness.RunTurnAsync(thread.Id, "First");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        harness.Bridge.Emit(new AgentBackgroundWorkChanged(thread.Id, null, now,
            [new AgentBackgroundCall(Guid.NewGuid(), "render")], WaitsForTurn: false));
        harness.Bridge.Emit(new AgentNextMessagePredicted(thread.Id, null, now, "Play it"));
        Assert.That(await TestLimits.UntilAsync(() =>
            harness.Runtime.GetBackgroundWork(thread.Id) is not null && harness.Runtime.GetPredictedMessage(thread.Id) == "Play it"), Is.True);

        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        RemoteThreadEvents snapshot = await harness.NextEventsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Replace, Is.True);
            Assert.That(Types(snapshot.Events), Is.EqualTo(new[] { "turnStarted", "userMessage", "assistantMessageCompleted", "turnCompleted" }));
        });

        var live = new List<RemoteTimelineEntry>();
        harness.Bridge.Emit(new AgentErrorNotice(thread.Id, null, now, "Before"));
        harness.Bridge.Emit(new AgentAssistantTextDelta(thread.Id, null, now, "A", "m1"));
        harness.Bridge.Emit(new AgentBackgroundWorkChanged(thread.Id, null, now, [], WaitsForTurn: false));
        harness.Bridge.Emit(new AgentNextMessagePredicted(thread.Id, null, now, "Later"));
        harness.Bridge.Emit(new AgentAssistantTextDelta(thread.Id, null, now, "B", "m1"));
        harness.Bridge.Emit(new AgentErrorNotice(thread.Id, null, now, "After"));
        while (live.Count(entry => Type(entry) == "errorNotice") < 2 || live.All(entry => Type(entry) != "assistantTextDelta"))
        {
            RemoteThreadEvents events = await harness.NextEventsAsync();
            foreach (RemoteTimelineEntry entry in events.Events)
            {
                string? type = Type(entry);
                Assert.That(type, Is.Not.EqualTo("backgroundWorkChanged").And.Not.EqualTo("nextMessagePredicted"));
                live.Add(entry);
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(live.Where(entry => Type(entry) == "errorNotice")
                .Select(entry => entry.Event.GetProperty("message").GetString()), Is.EqualTo(new[] { "Before", "After" }));
            IEnumerable<RemoteTimelineEntry> deltas = live.Where(entry => Type(entry) == "assistantTextDelta");
            Assert.That(deltas, Is.Not.Empty);
            Assert.That(string.Concat(deltas.Select(entry => entry.Event.GetProperty("text").GetString())), Is.EqualTo("AB"),
                "the dropped events do not split the text in order");
        });
    }

    [AvaloniaTest]
    public async Task A_linked_computer_with_threads_background_gets_the_present_state_after_the_stored_part_once()
    {
        await using var harness = await Harness.StartAsync(_directory, isComputer: true);
        await harness.ReconnectAsync(background: true);
        var thread = await harness.CreateThreadAsync();
        harness.Bridge.Script = (request, _) =>
        {
            harness.Bridge.Emit(new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "Done", "m"));
            return Task.CompletedTask;
        };
        await harness.RunTurnAsync(thread.Id, "First");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        harness.Bridge.Emit(new AgentBackgroundWorkChanged(thread.Id, null, now,
            [new AgentBackgroundCall(Guid.NewGuid(), "render")], WaitsForTurn: true));
        harness.Bridge.Emit(new AgentNextMessagePredicted(thread.Id, null, now, "Play it"));
        Assert.That(await TestLimits.UntilAsync(() =>
            harness.Runtime.GetBackgroundWork(thread.Id) is not null && harness.Runtime.GetPredictedMessage(thread.Id) == "Play it"), Is.True);

        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        var notifications = new List<RemoteThreadEvents>();
        while (notifications.SelectMany(events => events.Events).All(entry => Type(entry) != "nextMessagePredicted"))
            notifications.Add(await harness.NextEventsAsync());

        Assert.Multiple(() =>
        {
            Assert.That(notifications[0].Replace, Is.True);
            Assert.That(Types(notifications.SelectMany(events => events.Events)), Is.EqualTo(new[]
            {
                "turnStarted", "userMessage", "assistantMessageCompleted", "turnCompleted", "backgroundWorkChanged", "nextMessagePredicted"
            }));
            Assert.That(notifications.SelectMany(events => events.Events).Count(entry => Type(entry) == "backgroundWorkChanged"), Is.EqualTo(1));
            Assert.That(notifications.SelectMany(events => events.Events).Count(entry => Type(entry) == "nextMessagePredicted"), Is.EqualTo(1));
        });

        await harness.Runtime.SetModelAsync(harness.ProjectFile, thread.Id, "another-model", null);
        RemoteThreadEvents changed = await harness.NextEventsAsync();
        Assert.That(Types(changed.Events), Is.EqualTo(new[] { "threadModelChanged" }), "the state is not told again");
    }

    [AvaloniaTest]
    public async Task A_phone_watches_a_turn_the_desktop_started()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string output = new('o', 40 * 1024);
        harness.Bridge.Script = async (request, cancellationToken) =>
        {
            // The turn's start and message are on their way to the store, ahead of anything queued after this.
            reached.TrySetResult();
            await subscribed.Task.WaitAsync(cancellationToken);
            for (int index = 0; index < 50; index++)
                harness.Bridge.Emit(new AgentAssistantTextDelta(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "x", "m1"));
            harness.Bridge.Emit(new AgentToolCallStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "call-1", "read"));
            harness.Bridge.Emit(new AgentToolCallCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "call-1",
                AgentToolStatus.Completed, [new AgentToolOutput("text", output)]));
            await harness.Bridge.AskPermissionAsync(request, "Beutl write", "beutl", cancellationToken);
        };
        var seenByDesktop = new List<AgentTimelineEvent>();
        var callbacks = new AgentTurnCallbacks(seenByDesktop.Add,
            (_, _) => Task.FromResult(AgentPermissionDecision.AllowOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));
        Task<AgentTurnSummary> turn = harness.Runtime.RunTurnAsync(harness.ProjectFile, harness.Provider,
            new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Edit the title"), [], callbacks);
        await reached.Task.WaitAsync(s_timeout);

        var listed = await harness.RequestAsync<RemoteThreadList>(RemoteThreadMethods.List, new RemoteThreadListParams(harness.ProjectId));
        Assert.That(listed.Threads.Single().State, Is.EqualTo(RemoteAgentState.Working));

        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        var started = await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        Assert.That(started.IsRunning, Is.True);
        RemoteThreadEvents snapshot = await harness.NextEventsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Replace, Is.True);
            Assert.That(snapshot.TurnId, Is.EqualTo(started.TurnId));
            Assert.That(Types(snapshot.Events), Is.EqualTo(new[] { "turnStarted", "userMessage" }), "the turn so far");
        });

        subscribed.SetResult();
        var live = new List<RemoteTimelineEntry>();
        while (!live.Any(entry => Type(entry) == "turnCompleted"))
        {
            RemoteThreadEvents events = await harness.NextEventsAsync();
            Assert.That(events.Replace, Is.False);
            live.AddRange(events.Events);
        }
        await turn.WaitAsync(s_timeout);

        var deltas = live.Where(entry => Type(entry) == "assistantTextDelta").ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(deltas.Length, Is.LessThan(50), "deltas arriving together are joined");
            Assert.That(string.Concat(deltas.Select(entry => entry.Event.GetProperty("text").GetString())), Is.EqualTo(new string('x', 50)));
            Assert.That(Types(live).Where(type => type != "assistantTextDelta"),
                Is.EqualTo(new[] { "toolCallStarted", "toolCallCompleted", "permissionRequested", "permissionResolved", "turnCompleted" }));
            var completed = live.Single(entry => Type(entry) == "toolCallCompleted");
            Assert.That(completed.IsCut, Is.True, "a large output is cut");
            Assert.That(completed.Event.GetRawText().Length, Is.LessThanOrEqualTo(RemoteThreadStreams.MaxEntryBytes));
            Assert.That(seenByDesktop.OfType<AgentToolCallCompleted>().Single().Outputs![0].Text, Is.EqualTo(output),
                "the desktop's own callbacks get the whole event");
        });

        var whole = await harness.RequestAsync<RemoteToolOutput>(RemoteThreadMethods.ToolOutput,
            new RemoteToolOutputParams(harness.ProjectId, thread.Id.ToString("D"), "call-1"));
        Assert.That(whole.IsComplete, Is.True);
        Assert.That(whole.Outputs.Single().Text, Is.EqualTo(output));

        // A phone that comes back without its session asks again, and gets the finished turn to replace its copy.
        await harness.ReconnectAsync();
        var again = await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        RemoteThreadEvents resync = await harness.NextEventsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(again.IsRunning, Is.False);
            Assert.That(resync.Replace, Is.True);
            Assert.That(resync.TurnId, Is.EqualTo(started.TurnId));
            Assert.That(Type(resync.Events[^1]), Is.EqualTo("turnCompleted"));
        });

        await harness.RequestAsync<JsonElement>(RemoteThreadMethods.Unsubscribe, reference);
        await harness.Runtime.RunTurnAsync(harness.ProjectFile, harness.Provider,
            new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Unwatched"), [], callbacks).WaitAsync(s_timeout);
        await Task.Delay(300);
        Assert.That(harness.PendingEvents, Is.Zero, "an unsubscribed thread sends nothing");
    }

    [AvaloniaTest]
    public async Task Rewinding_a_turn_notifies_a_subscribed_phone_before_the_retry_turn()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var first = await harness.RunTurnAsync(thread.Id, "First");
        var second = await harness.RunTurnAsync(thread.Id, "Second");
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        var snapshot = await harness.NextNotificationAsync();
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Method, Is.EqualTo(RemoteThreadMethods.Event));
            Assert.That(snapshot.Events!.Replace, Is.True);
            Assert.That(snapshot.Events.TurnId, Is.EqualTo(second.TurnId.ToString("D")));
        });

        await harness.Runtime.RewindTurnAsync(harness.ProjectFile, thread.Id, second.TurnId);
        var retry = await harness.RunTurnAsync(thread.Id, "Retry");

        var rewound = await harness.NextNotificationAsync();
        var retryEvents = new List<RemoteTimelineEntry>();
        while (retryEvents.Count == 0 || Type(retryEvents[^1]) != "turnCompleted")
        {
            var notification = await harness.NextNotificationAsync();
            Assert.That(notification.Method, Is.EqualTo(RemoteThreadMethods.Event));
            retryEvents.AddRange(notification.Events!.Events);
        }
        Assert.Multiple(() =>
        {
            Assert.That(rewound.Method, Is.EqualTo(RemoteThreadMethods.Rewound));
            Assert.That(rewound.Rewound, Is.EqualTo(new RemoteThreadRewound(
                thread.Id.ToString("D"), second.TurnId.ToString("D"), first.TurnId.ToString("D"))));
            Assert.That(Types(retryEvents), Is.EqualTo(new[] { "turnStarted", "userMessage", "turnCompleted" }));
            Assert.That(Messages(retryEvents), Is.EqualTo(new[] { "Retry" }));
            Assert.That(retryEvents.All(entry => entry.Event.GetProperty("turnId").GetString() == retry.TurnId.ToString("D")),
                Is.True, "only the retry turn follows the rewind");
        });
    }

    [AvaloniaTest]
    public async Task Rewinding_the_only_turn_leaves_no_turn_to_keep()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var first = await harness.RunTurnAsync(thread.Id, "First");
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        var snapshot = await harness.NextNotificationAsync();
        Assert.That(snapshot.Method, Is.EqualTo(RemoteThreadMethods.Event));

        await harness.Runtime.RewindTurnAsync(harness.ProjectFile, thread.Id, first.TurnId);
        var rewound = await harness.NextNotificationAsync();
        Assert.Multiple(() =>
        {
            Assert.That(rewound.Method, Is.EqualTo(RemoteThreadMethods.Rewound));
            Assert.That(rewound.Rewound, Is.EqualTo(new RemoteThreadRewound(
                thread.Id.ToString("D"), first.TurnId.ToString("D"), null)));
            Assert.That(rewound.Rewound!.ThroughTurnId, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task A_phone_without_the_rewind_capability_is_not_told_of_a_rewind()
    {
        await using var harness = await Harness.StartAsync(_directory);
        await harness.ReconnectAsync(rewind: false);
        var thread = await harness.CreateThreadAsync();
        var first = await harness.RunTurnAsync(thread.Id, "First");
        var second = await harness.RunTurnAsync(thread.Id, "Second");
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        var snapshot = await harness.NextNotificationAsync();
        Assert.That(snapshot.Method, Is.EqualTo(RemoteThreadMethods.Event));

        await harness.Runtime.RewindTurnAsync(harness.ProjectFile, thread.Id, second.TurnId);
        var retry = await harness.RunTurnAsync(thread.Id, "Retry");

        var retryEvents = new List<RemoteTimelineEntry>();
        while (retryEvents.Count == 0 || Type(retryEvents[^1]) != "turnCompleted")
        {
            var notification = await harness.NextNotificationAsync();
            Assert.That(notification.Method, Is.EqualTo(RemoteThreadMethods.Event), "no rewind notification");
            retryEvents.AddRange(notification.Events!.Events);
        }
        Assert.Multiple(() =>
        {
            Assert.That(Types(retryEvents), Is.EqualTo(new[] { "turnStarted", "userMessage", "turnCompleted" }));
            Assert.That(Messages(retryEvents), Is.EqualTo(new[] { "Retry" }));
            Assert.That(retryEvents.All(entry => entry.Event.GetProperty("turnId").GetString() == retry.TurnId.ToString("D")),
                Is.True);
            Assert.That(harness.PendingEvents, Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task A_rewind_while_a_subscribe_reads_the_thread_follows_the_initial_snapshot()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var first = await harness.RunTurnAsync(thread.Id, "First");
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        AgentTurnSummary? second = null;
        AgentTurnSummary? retry = null;
        bool ran = false;
        harness.Sources.AfterObserve = async _ =>
        {
            if (ran)
                return;
            ran = true;
            // Queue pre-rewind events, the rewind, and post-rewind retry events in one pending buffer
            // before Subscription.Start flushes them, exercising both FlushBatch boundaries.
            second = await harness.RunTurnAsync(thread.Id, "Second");
            await harness.Runtime.RewindTurnAsync(harness.ProjectFile, thread.Id, second.TurnId);
            retry = await harness.RunTurnAsync(thread.Id, "Retry");
        };

        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);

        var snapshot = await harness.NextNotificationAsync();
        var beforeRewind = await harness.NextNotificationAsync();
        var rewind = await harness.NextNotificationAsync();
        var afterRewind = await harness.NextNotificationAsync();
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Method, Is.EqualTo(RemoteThreadMethods.Event));
            Assert.That(snapshot.Events!.Replace, Is.True);
            Assert.That(snapshot.Events.TurnId, Is.EqualTo(first.TurnId.ToString("D")));
            Assert.That(Messages(snapshot.Events.Events), Is.EqualTo(new[] { "First" }),
                "the snapshot was read before the queued turns and rewind");

            Assert.That(beforeRewind.Method, Is.EqualTo(RemoteThreadMethods.Event));
            Assert.That(beforeRewind.Events!.Replace, Is.False);
            Assert.That(Types(beforeRewind.Events.Events), Is.EqualTo(new[] { "turnStarted", "userMessage", "turnCompleted" }));
            Assert.That(Messages(beforeRewind.Events.Events), Is.EqualTo(new[] { "Second" }));
            Assert.That(beforeRewind.Events.Events.All(entry => entry.Event.GetProperty("turnId").GetString() == second!.TurnId.ToString("D")),
                Is.True, "pre-rewind events flush before the rewind notification");

            Assert.That(rewind.Method, Is.EqualTo(RemoteThreadMethods.Rewound));
            Assert.That(rewind.Rewound, Is.EqualTo(new RemoteThreadRewound(
                thread.Id.ToString("D"), second!.TurnId.ToString("D"), first.TurnId.ToString("D"))));

            Assert.That(afterRewind.Method, Is.EqualTo(RemoteThreadMethods.Event));
            Assert.That(afterRewind.Events!.Replace, Is.False);
            Assert.That(Types(afterRewind.Events.Events), Is.EqualTo(new[] { "turnStarted", "userMessage", "turnCompleted" }));
            Assert.That(Messages(afterRewind.Events.Events), Is.EqualTo(new[] { "Retry" }));
            Assert.That(afterRewind.Events.Events.All(entry => entry.Event.GetProperty("turnId").GetString() == retry!.TurnId.ToString("D")),
                Is.True, "post-rewind retry events flush after the rewind notification");

            Assert.That(harness.PendingEvents, Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task A_rewind_after_unsubscribe_sends_nothing()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        await harness.RunTurnAsync(thread.Id, "First");
        var second = await harness.RunTurnAsync(thread.Id, "Second");
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        var snapshot = await harness.NextNotificationAsync();
        Assert.That(snapshot.Method, Is.EqualTo(RemoteThreadMethods.Event));

        await harness.RequestAsync<JsonElement>(RemoteThreadMethods.Unsubscribe, reference);
        await harness.Runtime.RewindTurnAsync(harness.ProjectFile, thread.Id, second.TurnId);
        await harness.RunTurnAsync(thread.Id, "Retry");
        await Task.Delay(300);
        Assert.That(harness.PendingEvents, Is.Zero);
    }

    [AvaloniaTest]
    public async Task Joined_Japanese_deltas_arrive_whole()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Bridge.Script = async (request, cancellationToken) =>
        {
            await subscribed.Task.WaitAsync(cancellationToken);
            // Small deltas in quick succession join; each Japanese character takes six bytes once escaped.
            for (int index = 0; index < 200; index++)
                harness.Bridge.Emit(new AgentAssistantTextDelta(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow,
                    "日本語の文章を少しずつ書いています。", "m1"));
        };
        var callbacks = new AgentTurnCallbacks(_ => { },
            (_, _) => Task.FromResult(AgentPermissionDecision.AllowOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        Task<AgentTurnSummary> turn = harness.Runtime.RunTurnAsync(harness.ProjectFile, harness.Provider,
            new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Write"), [], callbacks);
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        subscribed.SetResult();
        await turn.WaitAsync(s_timeout);

        var live = new List<RemoteTimelineEntry>();
        while (!live.Any(entry => Type(entry) == "turnCompleted"))
            live.AddRange((await harness.NextEventsAsync()).Events);
        var deltas = live.Where(entry => Type(entry) == "assistantTextDelta").ToList();
        Assert.Multiple(() =>
        {
            Assert.That(deltas, Is.Not.Empty);
            Assert.That(deltas.Where(entry => entry.IsCut), Is.Empty, "a joined delta fits in one entry");
        });
    }

    [AvaloniaTest]
    public async Task An_unsubscribe_while_the_thread_is_read_stops_its_events()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Sources.BeforeObserve = () =>
        {
            reading.TrySetResult();
            return release.Task;
        };
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));

        Task<RemoteThreadSubscribed> subscribe = harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        await reading.Task.WaitAsync(s_timeout);
        await harness.RequestAsync<object>(RemoteThreadMethods.Unsubscribe, reference);
        release.SetResult();
        await subscribe;

        await harness.Runtime.SetModelAsync(harness.ProjectFile, thread.Id, "another-model", null);
        await Task.Delay(500);
        Assert.That(harness.PendingEvents, Is.Zero, "the phone unsubscribed before the subscribe finished");
    }

    [AvaloniaTest]
    public async Task An_unsubscribe_while_the_project_is_looked_up_stops_its_events()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var looking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Sources.BeforeList = () =>
        {
            looking.TrySetResult();
            return release.Task;
        };
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));

        Task<RemoteThreadSubscribed> subscribe = harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        await looking.Task.WaitAsync(s_timeout);
        await harness.RequestAsync<object>(RemoteThreadMethods.Unsubscribe, reference);
        release.SetResult();
        await subscribe;

        await harness.Runtime.SetModelAsync(harness.ProjectFile, thread.Id, "another-model", null);
        await Task.Delay(500);
        Assert.That(harness.PendingEvents, Is.Zero, "the phone unsubscribed before its subscribe found the thread");
    }

    [AvaloniaTest]
    public async Task A_subscribe_cancelled_before_it_is_kept_sends_nothing()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledOnHost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Sources.AfterObserve = async cancellationToken =>
        {
            observed.TrySetResult();
            // Returns the observation once the phone cancelled, as a read finishing just then would.
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            catch (OperationCanceledException) { cancelledOnHost.TrySetResult(); }
        };
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));

        using var cancel = new CancellationTokenSource();
        Task<RemoteThreadSubscribed> subscribe = harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference, cancel.Token);
        await observed.Task.WaitAsync(s_timeout);
        cancel.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(() => subscribe);
        await cancelledOnHost.Task.WaitAsync(s_timeout);

        await Task.Delay(500);
        await harness.Runtime.SetModelAsync(harness.ProjectFile, thread.Id, "another-model", null);
        await Task.Delay(500);
        Assert.Multiple(() =>
        {
            Assert.That(harness.PendingEvents, Is.Zero, "a cancelled subscribe keeps nothing");
            Assert.That(harness.Streams.HeldThreads, Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task A_session_that_ends_during_its_first_subscribe_leaves_nothing_behind()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Sources.BeforeObserve = () =>
        {
            reading.TrySetResult();
            return release.Task;
        };
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));

        Task<RemoteThreadSubscribed> subscribe = harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        await reading.Task.WaitAsync(s_timeout);
        await harness.ReconnectAsync();
        release.SetResult();
        await Assert.CatchAsync<Exception>(() => subscribe);

        var deadline = DateTime.UtcNow + s_timeout;
        while (harness.Streams.HeldSessions > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        Assert.That(harness.Streams.HeldSessions, Is.Zero, "the ended session is dropped");
    }

    [AvaloniaTest]
    public async Task A_subscribe_to_a_missing_thread_leaves_nothing_behind()
    {
        await using var harness = await Harness.StartAsync(_directory);
        for (int index = 0; index < 3; index++)
        {
            int code = await CodeOfAsync(harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe,
                new RemoteThreadParams(harness.ProjectId, Guid.NewGuid().ToString("D"))));
            Assert.That(code, Is.EqualTo(RemoteErrorCodes.ThreadNotFound));
        }
        Assert.That(harness.Streams.HeldThreads, Is.Zero);
    }

    [AvaloniaTest]
    public async Task A_subscribe_overlapping_failed_ones_still_gets_its_events()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var firstReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLast = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        // The first subscribe reads the thread until released, then fails; the last one is still reading meanwhile.
        harness.Sources.BeforeObserve = async () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstReading.TrySetResult();
                await releaseFirst.Task;
                throw new IOException("The thread could not be read.");
            }
            lastReading.TrySetResult();
            await releaseLast.Task;
        };
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));

        Task<RemoteThreadSubscribed> first = harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        await firstReading.Task.WaitAsync(s_timeout);
        // One more fails before it reads anything.
        await CodeOfAsync(harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe,
            reference with { ProjectId = Guid.NewGuid().ToString("D") }));
        Task<RemoteThreadSubscribed> last = harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        await lastReading.Task.WaitAsync(s_timeout);
        releaseFirst.SetResult();
        await Assert.CatchAsync<Exception>(() => first);
        releaseLast.SetResult();
        await last;

        Assert.That((await harness.NextEventsAsync()).Replace, Is.True, "the last subscribe is kept");
    }

    [AvaloniaTest]
    public async Task A_tool_output_keeps_its_input_when_dropping_binary_data_is_enough()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var input = JsonSerializer.SerializeToElement(new { text = new string('i', 60 * 1024) });
        string data = Convert.ToBase64String(new byte[75 * 1024]);
        harness.Bridge.Script = (request, _) =>
        {
            harness.Bridge.Emit(new AgentToolCallStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "call-1", "render",
                Input: input));
            harness.Bridge.Emit(new AgentToolCallCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "call-1",
                AgentToolStatus.Completed, [new AgentToolOutput("image", MimeType: "image/png", Data: data)]));
            return Task.CompletedTask;
        };
        var callbacks = new AgentTurnCallbacks(_ => { },
            (_, _) => Task.FromResult(AgentPermissionDecision.AllowOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));
        await harness.Runtime.RunTurnAsync(harness.ProjectFile, harness.Provider,
            new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Render"), [], callbacks).WaitAsync(s_timeout);

        var output = await harness.RequestAsync<RemoteToolOutput>(RemoteThreadMethods.ToolOutput,
            new RemoteToolOutputParams(harness.ProjectId, thread.Id.ToString("D"), "call-1"));
        Assert.Multiple(() =>
        {
            Assert.That(output.IsComplete, Is.False);
            Assert.That(output.Outputs.Single().Data, Is.Null);
            Assert.That(output.Input?.GetRawText(), Is.EqualTo(input.GetRawText()), "the input fits once the data is gone");
        });
    }

    [Test]
    public void A_completed_call_too_large_to_cut_still_completes_on_the_phone()
    {
        var completed = new AgentToolCallCompleted(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "call-1", AgentToolStatus.Completed,
            [new AgentToolOutput("resource_link", Uri: "data:text/plain," + new string('u', 20 * 1024))]);

        RemoteTimelineEntry entry = RemoteThreadStreams.Entry(completed);
        Assert.Multiple(() =>
        {
            Assert.That(entry.IsCut, Is.True);
            Assert.That(Type(entry), Is.EqualTo("toolCallCompleted"));
            Assert.That(entry.Event.GetProperty("toolCallId").GetString(), Is.EqualTo("call-1"));
            Assert.That(entry.Event.GetProperty("status").GetString(), Is.EqualTo("completed"));
        });
    }

    [AvaloniaTest]
    public async Task A_large_turn_arrives_whole_and_desktop_changes_follow()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        // Japanese text takes several bytes a character, and more once escaped in JSON.
        string japanese = string.Concat(Enumerable.Repeat("日本語の出力です。", 12_000));
        harness.Bridge.Script = (request, _) =>
        {
            for (int index = 0; index < 20; index++)
            {
                harness.Bridge.Emit(new AgentToolCallStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, $"call-{index}", "read"));
                harness.Bridge.Emit(new AgentToolCallCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, $"call-{index}",
                    AgentToolStatus.Completed, [new AgentToolOutput("text", japanese)]));
            }
            return Task.CompletedTask;
        };
        var callbacks = new AgentTurnCallbacks(_ => { },
            (_, _) => Task.FromResult(AgentPermissionDecision.AllowOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));
        await harness.Runtime.RunTurnAsync(harness.ProjectFile, harness.Provider,
            new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Read everything"), [], callbacks).WaitAsync(s_timeout);
        int stored = (await harness.Runtime.LoadTimelineAsync(harness.ProjectFile, thread.Id)).Count;

        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        var first = await harness.NextEventsAsync();
        var snapshot = new List<RemoteTimelineEntry>(first.Events);
        int messages = 1;
        while (snapshot.Count < stored)
        {
            var next = await harness.NextEventsAsync();
            Assert.That(next.Replace, Is.False, "only the first message replaces the turn");
            snapshot.AddRange(next.Events);
            messages++;
        }
        Assert.Multiple(() =>
        {
            Assert.That(first.Replace, Is.True);
            Assert.That(messages, Is.GreaterThan(1), "the turn needs more than one message");
            Assert.That(snapshot, Has.Count.EqualTo(stored), "the whole turn, from its start");
            Assert.That(Type(snapshot[0]), Is.EqualTo("turnStarted"));
        });

        await harness.Runtime.SetModelAsync(harness.ProjectFile, thread.Id, "another-model", null);
        var changed = await harness.NextEventsAsync();
        Assert.That(Types(changed.Events), Is.EqualTo(new[] { "threadModelChanged" }), "a change saved on the desktop");

        var output = await harness.RequestAsync<RemoteToolOutput>(RemoteThreadMethods.ToolOutput,
            new RemoteToolOutputParams(harness.ProjectId, thread.Id.ToString("D"), "call-0"));
        Assert.That(output.IsComplete, Is.False);
        Assert.That(JsonSerializer.SerializeToUtf8Bytes(output, RemoteJson.Options).Length, Is.LessThanOrEqualTo(RemoteProtocol.MaxMessageBytes));
    }

    [AvaloniaTest]
    public async Task A_phone_without_paging_gets_the_whole_list_when_it_fits_the_message()
    {
        await using var harness = await Harness.StartAsync(_directory);
        string title = new('x', 50 * 1024);
        await harness.Runtime.CreateThreadAsync(harness.ProjectFile, harness.Provider, title);
        await harness.Runtime.CreateThreadAsync(harness.ProjectFile, harness.Provider, title);

        var request = new { projectId = harness.ProjectId };
        var page = await harness.RequestAsync<RemoteThreadList>(RemoteThreadMethods.List, request);
        Assert.That(page.Threads, Has.Count.EqualTo(1));
        Assert.That(page.Next, Is.Not.Null);

        await harness.ReconnectAsync(paging: false);
        var list = await harness.RequestAsync<RemoteThreadList>(RemoteThreadMethods.List, request);
        Assert.That(list.Threads, Has.Count.EqualTo(2));
        Assert.That(list.Next, Is.Null);
        Assert.That(RemoteJson.Utf8Length(RemoteJson.ToElement(list)),
            Is.InRange(RemoteThreadStreams.MaxPageBytes + 1, RemoteProtocol.MaxMessageBytes - 1));

        await harness.Runtime.CreateThreadAsync(harness.ProjectFile, harness.Provider, title);
        Assert.That(await CodeOfAsync(harness.RequestAsync<RemoteThreadList>(RemoteThreadMethods.List, request)),
            Is.EqualTo(RemoteErrorCodes.InternalError), "an oversized legacy response must not silently lose threads");
    }

    [AvaloniaTest]
    public async Task A_phone_can_list_every_thread_across_count_and_byte_limits()
    {
        await using var harness = await Harness.StartAsync(_directory);
        foreach (int length in new[] { 30000, 10000, 10000, 4, 5, 6 })
            await harness.Runtime.CreateThreadAsync(harness.ProjectFile, harness.Provider, new string('題', length));

        var expected = await harness.Runtime.ListThreadsAsync(harness.ProjectFile);
        var ids = new List<string>();
        var request = new RemoteThreadListParams(harness.ProjectId, Limit: 2);
        do
        {
            var page = await harness.RequestAsync<RemoteThreadList>(RemoteThreadMethods.List, request);
            Assert.That(page.Threads.Count, Is.InRange(1, 2));
            Assert.That(RemoteJson.Utf8Length(RemoteJson.ToElement(page)), Is.LessThan(RemoteProtocol.MaxMessageBytes));
            ids.AddRange(page.Threads.Select(thread => thread.Id));
            Assert.That(ids.Count, Is.LessThanOrEqualTo(expected.Count));
            request = request with { After = page.Next };
        } while (request.After is not null);
        Assert.That(ids, Is.EqualTo(expected.Select(thread => thread.Id.ToString("D"))));

        var first = await harness.RequestAsync<RemoteThreadList>(RemoteThreadMethods.List,
            new RemoteThreadListParams(harness.ProjectId));
        Assert.That(first.Next, Is.Not.Null, "the escaped titles exceed the byte budget without a count limit");
        Assert.That(await CodeOfAsync(harness.RequestAsync<RemoteThreadList>(RemoteThreadMethods.List,
            request with { After = Guid.NewGuid().ToString("D") })), Is.EqualTo(RemoteErrorCodes.InvalidParams));
    }

    [AvaloniaTest]
    [TestCase(11)]
    [TestCase(24)]
    public async Task History_restarts_when_compaction_moves_the_page_boundary(int count)
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var stored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Bridge.Script = async (request, ct) =>
        {
            for (int i = 0; i < count; i++)
                harness.Bridge.Emit(new AgentAssistantTextDelta(thread.Id, request.TurnId, DateTimeOffset.UtcNow,
                    new string('x', 9000), "m1"));
            await finish.Task.WaitAsync(ct);
        };
        int seen = 0;
        var callbacks = new AgentTurnCallbacks(entry =>
        {
            if (entry is AgentAssistantTextDelta && ++seen == count) stored.TrySetResult();
        }, (_, _) => Task.FromResult(AgentPermissionDecision.AllowOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));
        var turn = harness.Runtime.RunTurnAsync(harness.ProjectFile, harness.Provider,
            new AgentTurnRequest(thread.Id, Guid.NewGuid(), "First"), [], callbacks);
        var request = new RemoteThreadHistoryParams(harness.ProjectId, thread.Id.ToString("D"));
        RemoteThreadHistory newest;
        try
        {
            await stored.Task.WaitAsync(s_timeout);
            newest = await harness.RequestAsync<RemoteThreadHistory>(RemoteThreadMethods.History, request);
            Assert.That(newest.Anchor, Is.Not.Null);
            Assert.That(Type(newest.Events[0]), Is.EqualTo("assistantTextDelta"));
        }
        finally
        {
            finish.TrySetResult();
        }
        await turn.WaitAsync(s_timeout);

        var page = await harness.RequestAsync<RemoteThreadHistory>(RemoteThreadMethods.History,
            request with { Before = newest.Start, Anchor = newest.Anchor });
        Assert.That(page.Restart, Is.True);
        Assert.That(page.Start, Is.Zero);
        Assert.That(Messages(page.Events), Is.EqualTo(new[] { "First" }));
        Assert.That(Types(page.Events).Last(), Is.EqualTo("turnCompleted"));
        Assert.That(newest.Start < page.Events.Count, Is.EqualTo(count == 11), "old index inside or past the compacted turn");
    }

    [AvaloniaTest]
    public async Task History_comes_a_page_of_turns_at_a_time_newest_first()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var callbacks = new AgentTurnCallbacks(_ => { },
            (_, _) => Task.FromResult(AgentPermissionDecision.AllowOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));
        foreach (string text in new[] { "First", "Second", "Third" })
        {
            await harness.Runtime.RunTurnAsync(harness.ProjectFile, harness.Provider,
                new AgentTurnRequest(thread.Id, Guid.NewGuid(), text), [], callbacks).WaitAsync(s_timeout);
        }

        var newest = await harness.RequestAsync<RemoteThreadHistory>(RemoteThreadMethods.History,
            new RemoteThreadHistoryParams(harness.ProjectId, thread.Id.ToString("D"), MaxTurns: 2));
        Assert.Multiple(() =>
        {
            Assert.That(Messages(newest.Events), Is.EqualTo(new[] { "Second", "Third" }), "oldest first within the page");
            Assert.That(newest.HasMore, Is.True);
            Assert.That(newest.Start, Is.GreaterThan(0));
            Assert.That(newest.Anchor, Is.Not.Null);
        });

        // A new turn after this page does not change its boundary.
        await harness.Runtime.RunTurnAsync(harness.ProjectFile, harness.Provider,
            new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Fourth"), [], callbacks).WaitAsync(s_timeout);
        var older = await harness.RequestAsync<RemoteThreadHistory>(RemoteThreadMethods.History,
            new RemoteThreadHistoryParams(harness.ProjectId, thread.Id.ToString("D"),
                Before: newest.Start, MaxTurns: 2, Anchor: newest.Anchor));
        Assert.Multiple(() =>
        {
            Assert.That(older.Restart, Is.False);
            Assert.That(Messages(older.Events), Is.EqualTo(new[] { "First" }));
            Assert.That(older.HasMore, Is.False);
            Assert.That(older.Start, Is.Zero);
        });

        await harness.ReconnectAsync(paging: false);
        var legacy = await harness.RequestAsync<JsonElement>(RemoteThreadMethods.History,
            new RemoteThreadHistoryParams(harness.ProjectId, thread.Id.ToString("D"), MaxTurns: 1));
        Assert.That(legacy.GetProperty("hasMore").GetBoolean(), Is.True);
        Assert.That(legacy.TryGetProperty("anchor", out _), Is.False);
        Assert.That(legacy.TryGetProperty("restart", out _), Is.False);

        int code = await CodeOfAsync(harness.RequestAsync<RemoteThreadHistory>(RemoteThreadMethods.History,
            new RemoteThreadHistoryParams(harness.ProjectId, Guid.NewGuid().ToString("D"))));
        Assert.That(code, Is.EqualTo(RemoteErrorCodes.ThreadNotFound));
    }

    [Test]
    public void A_page_stays_under_the_message_cap_however_large_its_turn()
    {
        Guid thread = Guid.NewGuid(), turn = Guid.NewGuid();
        var events = new List<AgentTimelineEvent> { new AgentTurnStarted(thread, turn, DateTimeOffset.UtcNow) };
        for (int index = 0; index < 40; index++)
        {
            events.Add(new AgentToolCallCompleted(thread, turn, DateTimeOffset.UtcNow, $"call-{index}", AgentToolStatus.Completed,
                [new AgentToolOutput("text", new string('o', 10 * 1024))]));
        }

        var (entries, start) = RemoteThreadStreams.Page(events, events.Count, 10);
        int size = entries.Sum(entry => entry.Event.GetRawText().Length + 32);
        Assert.Multiple(() =>
        {
            Assert.That(size, Is.LessThanOrEqualTo(RemoteThreadStreams.MaxPageBytes));
            Assert.That(start, Is.GreaterThan(0), "the rest of the turn is on the next page");
            Assert.That(start + entries.Count, Is.EqualTo(events.Count));
        });
    }

    [Test]
    public void The_end_of_a_command_in_the_background_stays_in_the_turn_around_it()
    {
        Guid thread = Guid.NewGuid(), first = Guid.NewGuid(), second = Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentTimelineEvent[] events =
        [
            new AgentTurnStarted(thread, first, now),
            new AgentToolCallStarted(thread, first, now, "render", "Bash", IsBackground: true),
            new AgentTurnCompleted(thread, first, now),
            new AgentTurnStarted(thread, second, now),
            new AgentToolCallCompleted(thread, first, now, "render", AgentToolStatus.Completed),
            new AgentTurnCompleted(thread, second, now),
            new AgentToolCallCompleted(thread, first, now, "encode", AgentToolStatus.Completed),
        ];

        Assert.That(RemoteThreadStreams.TurnGroups(events), Is.EqualTo(new[] { (0, 3), (3, 7) }),
            "A phone replaces its copy of a turn with the turn's group.");
        Assert.That(RemoteThreadStreams.Page(events, events.Length, 1).Start, Is.EqualTo(3));
    }

    private static string? Type(RemoteTimelineEntry entry) => entry.Event.GetProperty("type").GetString();

    private static IEnumerable<string?> Types(IEnumerable<RemoteTimelineEntry> entries) => entries.Select(Type);

    private static IEnumerable<string?> Messages(IEnumerable<RemoteTimelineEntry> entries)
        => entries.Where(entry => Type(entry) == "userMessage").Select(entry => entry.Event.GetProperty("text").GetString());

    private static async Task<int> CodeOfAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (RemoteRpcException ex)
        {
            return ex.Code;
        }
        Assert.Fail("The request succeeded.");
        return 0;
    }

    // A project with an agent runtime on the test bridge, served by a RemoteControlService to a phone with the
    // threads capability.
    private sealed class Harness : IAsyncDisposable
    {
        private readonly List<IAsyncDisposable> _owned = [];
        private readonly Channel<(string Method, RemoteThreadEvents? Events, RemoteThreadRewound? Rewound)> _notifications =
            Channel.CreateUnbounded<(string Method, RemoteThreadEvents? Events, RemoteThreadRewound? Rewound)>();
        private RemoteControlService _service = null!;
        private RemoteIdentity _phone = null!;
        private RemoteConnection _connection;
        private bool _isComputer;

        public AgentTabTestBridge Bridge { get; } = new();

        public AgentRuntimeManager Runtime { get; private set; } = null!;

        public AgentProviderDescriptor Provider { get; } = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };

        public string ProjectFile { get; private set; } = null!;

        public string ProjectId { get; private set; } = null!;

        public int PendingEvents => _notifications.Reader.Count;

        public RuntimeSources Sources { get; private set; } = null!;

        public RemoteThreadStreams Streams => _service.Threads!;

        public static async Task<Harness> StartAsync(string directory, bool isComputer = false, TimeSpan? threadBatchDelay = null)
        {
            var harness = new Harness { _isComputer = isComputer };
            Directory.CreateDirectory(directory);
            Guid id = Guid.NewGuid();
            harness.ProjectFile = Path.Combine(directory, "Opening.bep");
            File.WriteAllText(harness.ProjectFile, new JsonObject { ["Id"] = id.ToString(), ["items"] = new JsonArray() }.ToJsonString());
            harness.ProjectId = id.ToString("D");
            harness.Runtime = new AgentRuntimeManager(harness.Bridge, new AgentThreadStore(Path.Combine(directory, "home")),
                new AgentBinaryLocator(probeVersions: false));
            harness._owned.Add(harness.Runtime);
            var api = RemoteTestPhone.CreateApi();
            harness._owned.Add(api);
            harness.Sources = new RuntimeSources(harness.Runtime, harness.ProjectFile);
            harness._service = new RemoteControlService(api, new NotificationService(), Path.Combine(directory, "remote"),
                harness.Sources, threadBatchDelay: threadBatchDelay);
            harness._owned.Insert(0, harness._service);
            harness._phone = RemoteIdentity.Create();
            await RemoteTestPhone.StartAsync(harness._service, harness._phone, isComputer);
            await harness.ReconnectAsync();
            return harness;
        }

        public Task<AgentThreadMetadata> CreateThreadAsync()
            => Runtime.CreateThreadAsync(ProjectFile, Provider, "Thread", AgentPermissionMode.Supervised);

        public Task<AgentTurnSummary> RunTurnAsync(Guid threadId, string text)
        {
            var callbacks = new AgentTurnCallbacks(_ => { },
                (_, _) => Task.FromResult(AgentPermissionDecision.AllowOnce),
                (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));
            return Runtime.RunTurnAsync(ProjectFile, Provider,
                new AgentTurnRequest(threadId, Guid.NewGuid(), text), [], callbacks).WaitAsync(s_timeout);
        }

        // A new client, and with it a new session, as after a reconnect that could not resume. The old session ends,
        // and its subscriptions with it.
        public async Task ReconnectAsync(bool paging = true, bool rewind = true, bool background = false)
        {
            if (_connection.Session is { } previous)
                await previous.CloseAsync();
            List<string> capabilities = [RemoteProjectMethods.Capability, RemoteThreadMethods.Capability];
            if (paging) capabilities.Add(RemoteThreadMethods.PagingCapability);
            if (rewind) capabilities.Add(RemoteThreadMethods.RewindCapability);
            if (background) capabilities.Add(RemoteThreadWriteMethods.BackgroundCapability);
            var client = RemoteTestPhone.CreateClient(_service, _phone, capabilities,
                (_, method, parameters) =>
                {
                    if (method == RemoteThreadMethods.Event)
                        _notifications.Writer.TryWrite((method,
                            parameters!.Value.Deserialize<RemoteThreadEvents>(RemoteJson.Options)!, null));
                    else if (method == RemoteThreadMethods.Rewound)
                        _notifications.Writer.TryWrite((method, null,
                            parameters!.Value.Deserialize<RemoteThreadRewound>(RemoteJson.Options)!));
                });
            _owned.Insert(0, client);
            _connection = await RemoteTestPhone.ConnectAsync(_service, client);
            await RequestAsync<RemoteProjectList>(RemoteProjectMethods.List, null);
        }

        public async Task<RemoteThreadEvents> NextEventsAsync()
        {
            var notification = await NextNotificationAsync();
            Assert.That(notification.Method, Is.EqualTo(RemoteThreadMethods.Event));
            return notification.Events!;
        }

        public async Task<(string Method, RemoteThreadEvents? Events, RemoteThreadRewound? Rewound)> NextNotificationAsync()
            => await _notifications.Reader.ReadAsync().AsTask().WaitAsync(s_timeout);

        public async Task<T> RequestAsync<T>(string method, object? parameters, CancellationToken cancellationToken = default)
        {
            JsonElement? element = parameters is null ? null : JsonSerializer.SerializeToElement(parameters, RemoteJson.Options);
            JsonElement result = await _connection.Session.RequestAsync(method, element, cancellationToken).WaitAsync(s_timeout);
            return result.ValueKind == JsonValueKind.Null ? default! : result.Deserialize<T>(RemoteJson.Options)!;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (IAsyncDisposable owned in _owned)
                await owned.DisposeAsync();
        }
    }

    // One project on a real agent runtime.
    private sealed class RuntimeSources(AgentRuntimeManager runtime, string projectFile) : IRemoteProjectSources, IRemoteThreadSource, IRemoteAgentHosts
    {
        // Held before a thread is observed, so a test can act while a subscribe is still reading the thread.
        public Func<Task>? BeforeObserve { get; set; }

        // Held once, before the next lookup of the project's threads.
        public Func<Task>? BeforeList { set => _beforeList = value; }

        // Held after a thread is observed, with the request's cancellation.
        public Func<CancellationToken, Task>? AfterObserve { get; set; }

        public event Action<string?>? Changed { add { } remove { } }

        public Task<IReadOnlyList<string>> GetRecentProjectsAsync() => Task.FromResult<IReadOnlyList<string>>([projectFile]);

        public Task<IReadOnlyList<string>> GetOpenProjectsAsync() => Task.FromResult<IReadOnlyList<string>>([]);

        public IReadOnlyList<AgentThreadActivity> GetActiveThreads() => runtime.GetActiveThreads();

        public async Task<IReadOnlyList<AgentThreadMetadata>> ListThreadsAsync(string file, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _beforeList, null) is { } before)
                await before();
            return await runtime.ListThreadsAsync(file, cancellationToken);
        }

        private Func<Task>? _beforeList;

        public string GetThumbnailPath(string file) => file + ".png";

        public Task<IReadOnlyList<AgentTimelineEvent>> LoadTimelineAsync(string file, Guid threadId, CancellationToken cancellationToken)
            => runtime.LoadTimelineAsync(file, threadId, cancellationToken);

        public async Task<AgentThreadObservation> ObserveThreadAsync(string file, Guid threadId, Action<AgentTimelineEvent> observer,
            Action<AgentThreadRewound>? onRewound, CancellationToken cancellationToken)
        {
            if (BeforeObserve is { } before)
                await before();
            var observation = await runtime.ObserveThreadAsync(file, threadId, observer, onRewound, cancellationToken);
            if (AfterObserve is { } after)
                await after(cancellationToken);
            return observation;
        }

        public Task<T> RunWithAgentHostAsync<T>(string? file, bool requireLoaded,
            Func<IAgentWorkspaceHost, IEditorContext?, Task<T>> action, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
