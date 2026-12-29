using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using Moq;

namespace Beutl.HeadlessUITests;

// What outlives a turn: the commands that an agent left in the background, and what it does by itself once they end.
public sealed class AgentTabBackgroundWorkTests
{
    private static readonly TimeSpan s_timeout = TestLimits.Hang;

    [AvaloniaTest]
    [TestCase("stop")]
    [TestCase("early")]
    [TestCase("failure")]
    public async Task QueueRetentionAcrossAutonomousTurns(string path)
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        Guid thread = await LeaveCommandRunningAsync(workspace, model, (_, _) => Task.CompletedTask);
        var bridge = workspace.Bridge;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (path == "early")
            bridge.BeforeTurn = gate.Task;
        bool started = false;
        bool continued = false;
        bridge.Script = (request, ct) =>
        {
            if (request.IsContinuation)
            {
                bridge.Emit(Work(thread));
                continued = true;
                return Task.CompletedTask;
            }
            started = true;
            return gate.Task.WaitAsync(ct);
        };
        model.Prompt = "first";
        Task run = model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => path == "early" ? model.IsRunning : started);
        model.Prompt = "second";
        await model.SendAsync();
        if (path == "failure")
        {
            bridge.Failure = request => new(thread, request.TurnId, DateTimeOffset.UtcNow, "failed");
            gate.SetResult();
        }
        else
            await model.StopAsync();
        await run.WaitAsync(s_timeout);
        gate.TrySetResult();
        bridge.Failure = null;
        EndCommand(bridge, thread);
        await HeadlessTestHelpers.WaitUntilAsync(() => continued && !model.IsRunning);
        string[] expected = path == "early" ? ["first", "second"] : ["second"];
        Assert.That(model.QueuedMessages.Select(message => message.Text), Is.EqualTo(expected));
        await model.PromoteQueuedMessageAsync(model.QueuedMessages.First());
        Assert.That(model.QueuedMessages, Is.Empty);
    }

    [AvaloniaTest]
    public async Task AScheduledMessageLetsTheHeldQueueGoOnOnceItsTimeComes(
        [Values] bool fromComposer, [Values] bool ownTurnRefused)
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        Guid thread = await LeaveCommandRunningAsync(workspace, model, (_, _) => Task.CompletedTask);
        var bridge = workspace.Bridge;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool reached = false;
        bool continued = false;
        var resetsAt = DateTimeOffset.UtcNow.AddHours(1);
        bridge.Script = (request, ct) =>
        {
            if (request.IsContinuation)
            {
                bridge.Emit(Work(thread));
                continued = true;
                return Task.CompletedTask;
            }
            if (request.Text == "A" && !reached)
            {
                reached = true;
                return gate.Task.WaitAsync(ct);
            }
            return Task.CompletedTask;
        };
        Func<AgentTurnRequest, AgentTurnFailed?> refused = request =>
        {
            bridge.Emit(new AgentUsageLimitsChanged(request.ThreadId, null, DateTimeOffset.UtcNow,
                [new(100, 300, resetsAt, IsReached: true)]));
            return new(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "You've hit your usage limit.", AgentDiagnosticKind.RateLimited);
        };
        bridge.Failure = refused;

        model.Prompt = "A";
        Task run = model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => reached);
        model.Prompt = "B";
        await model.SendAsync();
        gate.SetResult();
        await run.WaitAsync(s_timeout);

        await HeadlessTestHelpers.WaitUntilAsync(() => model.UsageNotice is { CanSend: true });
        if (fromComposer)
            model.Prompt = "C";
        await model.SendLimitedAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => model.QueuedMessages.Count == 2);

        bridge.Failure = ownTurnRefused ? refused : null;
        EndCommand(bridge, thread);
        await HeadlessTestHelpers.WaitUntilAsync(() => continued && !model.IsRunning);
        Assert.That(model.QueuedMessages.Select(message => message.Text), Does.Contain("B"),
            "A turn that the agent begins by itself before the time must not send held messages.");

        bridge.Failure = null;
        model.QueuedMessages.Single(message => message.SendAt is not null).SendAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        model.Controller!.SendScheduled();
        // The queue goes on in the same run.
        await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsRunning);

        Assert.That(workspace.Submissions.Select(item => item.Prompt).Where(prompt => prompt is "A" or "B" or "C"),
            Is.EqualTo(new[] { "A", fromComposer ? "C" : "A", "B" }));
    }

    // A Stop after the user scheduled a message holds the queue past it.
    [AvaloniaTest]
    public async Task ALaterStopHoldsTheQueuePastAScheduledMessage()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        Guid thread = await LeaveCommandRunningAsync(workspace, model, (_, _) => Task.CompletedTask);
        var bridge = workspace.Bridge;
        bool reached = false;
        bool continued = false;
        bridge.Script = (request, ct) =>
        {
            if (request.IsContinuation)
            {
                bridge.Emit(Work(thread));
                continued = true;
            }
            else if (request.Text == "A")
                reached = true;
            else
                return Task.CompletedTask;
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };

        model.Prompt = "A";
        Task run = model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => reached);
        model.Prompt = "B";
        await model.SendAsync();
        await model.StopAsync();
        await run.WaitAsync(s_timeout);
        await model.Controller!.SubmitAsync(new AgentQueuedMessage(workspace.Editor, workspace.ProviderDescriptors[0],
            "C", true, [], [], null)
        { SendAt = DateTimeOffset.UtcNow.AddHours(1) });
        EndCommand(bridge, thread);
        await HeadlessTestHelpers.WaitUntilAsync(() => continued);
        await model.StopAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsRunning);

        model.QueuedMessages.Single(message => message.SendAt is not null).SendAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        model.Controller!.SendScheduled();
        await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsRunning);

        Assert.That(model.QueuedMessages.Select(message => message.Text), Is.EqualTo(new[] { "B" }));
    }

    [AvaloniaTest]
    public async Task AMessageThatGaveWayToASteeredOneGoesOutAfterIt()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var node = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.NodeDownload = node.Task;

        model.Prompt = "A";
        Task run = model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => model.IsRunning);
        model.Prompt = "B";
        await model.SendAsync();
        await model.PromoteQueuedMessageAsync(model.QueuedMessages.Single());
        node.SetResult();
        await run.WaitAsync(s_timeout);
        await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsRunning);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(model.QueuedMessages, Is.Empty);
            Assert.That(model.Timeline.OfType<AgentUserItem>().Select(item => item.Text),
                Is.EqualTo(new[] { "B", "A" }));
        });
    }

    [AvaloniaTest]
    public async Task TheAgentGoesOnByItselfOnceACommandInTheBackgroundHasEnded()
    {
        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var bridge = workspace.Bridge;
        bridge.Script = async (request, ct) =>
        {
            if (request.IsContinuation)
            {
                bridge.Emit(Work(request.ThreadId));
                Assert.That(await bridge.AskPermissionAsync(request, "place_media", "beutl", ct), Is.EqualTo(AgentPermissionDecision.AllowOnce));
                bridge.Emit(Says(request, "The render is in the scene."));
            }
            else
            {
                LeaveRunning(bridge, request);
                bridge.Emit(Says(request, "I will place the intro when its render is done."));
            }
        };
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 390, 610);
        try
        {
            window.Show();
            model.Prompt = "Render the intro and place it.";
            await model.SendAsync().WaitAsync(s_timeout);
            Guid first = model.Timeline.OfType<AgentUserItem>().Single().TurnId!.Value;
            await HeadlessTestHelpers.WaitUntilAsync(() => model.BackgroundCommands.HasItems);
            var command = model.BackgroundCommands.Items.Single();
            Assert.Multiple(() =>
            {
                Assert.That(model.IsRunning, Is.False);
                Assert.That(model.HasBackgroundWork, Is.True);
                Assert.That((command.IsInProgress, command.CanStop), Is.EqualTo((true, true)), "It goes on, and can be stopped by itself.");
            });
            Capture(view, "background-between-turns");

            Guid thread = model.SelectedThread!.Id;
            bridge.Emit(new AgentToolCallCompleted(thread, first, DateTimeOffset.UtcNow, "render", AgentToolStatus.Completed,
                [new AgentToolOutput("text", "Rendered 120 frames")]));
            bridge.Emit(Work(thread));
            bridge.Emit(Work(thread, waitsForTurn: true));
            await HeadlessTestHelpers.WaitUntilAsync(() => model.HasActivePermission);
            Assert.That(model.IsRunning, Is.True);
            Capture(view, "background-went-on-asks");
            model.ActivePermission!.Respond(AgentPermissionDecision.AllowOnce);
            await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsRunning);

            var answers = model.Timeline.OfType<AgentAssistantItem>().ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(command.IsSuccessful, Is.True, "The call shows how it ended in the turn that made it.");
                Assert.That(model.Timeline.OfType<AgentUserItem>().Count(), Is.EqualTo(1));
                Assert.That(model.DisplayTimeline.OfType<AgentTimelineDividerItem>().Single().Text,
                    Is.EqualTo(AgentStrings.ContinuedAfterBackgroundWork));
                Assert.That(answers.Select(item => (item.Text, item.IsFinalTurnResponse, item.CanRetry)), Is.EqualTo(new[]
                {
                    ("I will place the intro when its render is done.", true, true),
                    ("The render is in the scene.", true, false)
                }), "No message began the second turn, so there is none to send again.");
                Assert.That(workspace.Submissions.Select(item => item.Editor), Is.All.SameAs(workspace.Editor));
                Assert.That(model.HasBackgroundWork, Is.False);
            });
            Capture(view, "background-went-on");

            // Read back from the disk, the thread shows the same.
            var transcript = new AgentThreadTimeline();
            transcript.Restore(await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, thread));
            Assert.That(transcript.Items.OfType<AgentToolItem>().Single(item => item.ToolCallId == "render").IsSuccessful, Is.True);
            Assert.That(transcript.Items.OfType<AgentAssistantItem>().Select(item => (item.Text, item.CanRetry)),
                Is.EqualTo(answers.Select(item => (item.Text, item.CanRetry))));
            Assert.That(transcript.Items.OfType<AgentTimelineDividerItem>().Count(), Is.EqualTo(1));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task ACommandInTheBackgroundOutlivesItsStoppedTurnAndTheNextOne()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var bridge = workspace.Bridge;
        bridge.Script = (request, ct) =>
        {
            if (request.Text != "Render the intro.")
                return Task.CompletedTask;
            LeaveRunning(bridge, request);
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };
        model.Prompt = "Render the intro.";
        Task run = model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => model.BackgroundCommands.HasItems);
        var command = model.BackgroundCommands.Items.Single();
        await model.StopAsync();
        await run.WaitAsync(s_timeout);
        Assert.That((command.IsInProgress, command.CanStop), Is.EqualTo((true, true)), "Stopping the turn leaves the command alone.");

        model.Prompt = "Add a title.";
        await model.SendAsync().WaitAsync(s_timeout);
        Assert.That(model.BackgroundCommands.Items, Is.EqualTo(new[] { command }), "The bar of the next turn still shows it.");

        var stopped = new List<(Guid, string)>();
        bridge.StopTask = (thread, turn, call) =>
        {
            stopped.Add((turn, call));
            bridge.Emit(new AgentToolCallCompleted(thread, turn, DateTimeOffset.UtcNow, call, AgentToolStatus.Cancelled));
            bridge.Emit(Work(thread));
            return AgentBackgroundStopResult.Requested;
        };
        await command.StopAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => !command.IsInProgress);
        Assert.Multiple(() =>
        {
            Assert.That(stopped, Is.EqualTo(new[] { (command.TurnId!.Value, "render") }));
            Assert.That(command.ShowStop, Is.False);
            Assert.That(model.IsRunning, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task AThreadIsKeptWithItsCommandWhichEndsWhenItsProjectIsLeft()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        int leases = 0;
        workspace.ThreadSessions.BeginProjectActivity = _ =>
        {
            leases++;
            return System.Reactive.Disposables.Disposable.Create(() => leases--);
        };
        workspace.Bridge.Script = (request, _) =>
        {
            LeaveRunning(workspace.Bridge, request);
            return Task.CompletedTask;
        };
        model.Prompt = "Render the intro.";
        await model.SendAsync().WaitAsync(s_timeout);
        Guid thread = model.SelectedThread!.Id;
        var project = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        await HeadlessTestHelpers.WaitUntilAsync(() => model.HasBackgroundWork);
        await model.NewThreadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(project.Find(thread), Is.Not.Null, "The agent goes on in it when the command ends.");
            Assert.That(leases, Is.EqualTo(1), "The project stays loaded for the command.");
            Assert.That(project.RunningCount, Is.Zero);
        });

        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => true, "left");
        Assert.That(workspace.Bridge.ClosedSessions, Is.Empty);
        workspace.ThreadSessions.StopTurnsOfProjectsNotLoaded(_ => false, "left");
        await HeadlessTestHelpers.WaitUntilAsync(() => project.Find(thread) is null);
        Assert.Multiple(() =>
        {
            Assert.That(workspace.Bridge.ClosedSessions, Is.EqualTo(new[] { thread }));
            Assert.That(workspace.Runtime.GetBackgroundWork(thread), Is.Null);
            Assert.That(leases, Is.Zero);
        });
    }

    [AvaloniaTest]
    public void AReadTranscriptKnowsWhichCommandsStillRun()
    {
        Guid thread = Guid.NewGuid(), first = Guid.NewGuid(), second = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        AgentTimelineEvent[] entries =
        [
            new AgentTurnStarted(thread, first, now),
            new AgentUserMessage(thread, first, now, "Render the intro."),
            new AgentToolCallStarted(thread, first, now, "render", "Bash", IsBackground: true),
            new AgentToolCallStarted(thread, first, now, "encode", "Bash", IsBackground: true),
            new AgentTurnCompleted(thread, first, now),
            new AgentTurnStarted(thread, second, now),
            new AgentUserMessage(thread, second, now, "Add a title."),
            new AgentTurnCompleted(thread, second, now),
        ];
        var transcript = new AgentThreadTimeline(_ => Task.CompletedTask);
        transcript.RestorePrepared(entries, entries, Work(thread, [new AgentBackgroundCall(first, "render")]));
        var tools = transcript.Items.OfType<AgentToolItem>().ToDictionary(item => item.ToolCallId);
        Assert.Multiple(() =>
        {
            Assert.That((tools["render"].IsInProgress, tools["render"].CanStop), Is.EqualTo((true, true)));
            Assert.That((tools["encode"].IsInProgress, tools["encode"].CanStop), Is.EqualTo((false, false)), "It ended with an earlier session.");
            Assert.That(transcript.BackgroundCommands.Items, Is.EqualTo(new[] { tools["render"] }));
        });

        // Its session closed without a word about it.
        transcript.ApplyEntry(Work(thread));
        Assert.Multiple(() =>
        {
            Assert.That(tools["render"].IsInProgress, Is.False);
            Assert.That(tools["render"].Status, Is.EqualTo(AgentStrings.Stopped));
        });
    }

    // The tab that sent the message is closed when the command ends, so no editor of the project is open for the turn the
    // agent begins by itself, and the main window shows what it asks (#6237).
    [AvaloniaTest]
    public async Task AnAgentThatGoesOnByItselfWithItsTabClosedAsksInTheMainWindow()
    {
        var editorNotices = new AgentTabPhase5Tests.RecordingNotifications();
        var windowNotices = new AgentTabPhase5Tests.RecordingNotifications();
        var sound = new AgentTabPhase5Tests.RecordingSound();
        await using var workspace = SupervisedWorkspace(editorNotices, windowNotices, sound);
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var bridge = workspace.Bridge;
        AgentPermissionDecision? decision = null;
        Guid thread = await LeaveCommandRunningAsync(workspace, model, async (request, ct) =>
        {
            decision = await bridge.AskPermissionAsync(request, "place_media", "beutl", ct);
            bridge.Emit(Says(request, "The render is in the scene."));
        });
        model.Dispose();

        EndCommand(bridge, thread);
        AgentThreadController controller = workspace.ThreadSessions.ForProject(workspace.ProjectPath).Find(thread)!;
        await HeadlessTestHelpers.WaitUntilAsync(() => controller.PendingPermissions.Count == 1);
        Assert.Multiple(() =>
        {
            Assert.That(workspace.Submissions.Select(item => item.Editor), Is.EqualTo(new[] { workspace.Editor, null }),
                "The agent went on without an editor.");
            Assert.That(Shown(windowNotices), Is.EqualTo(new[] { (AgentStrings.NotificationApproval, NotificationType.Warning) }));
            Assert.That(Shown(editorNotices),
                Is.EqualTo(new[] { (AgentStrings.NotificationCompleted, NotificationType.Information) }),
                "Only the message's turn, while its tab was open.");
            Assert.That(sound.Count, Is.EqualTo(2));
        });

        using var reopened = workspace.CreateWorkspace(workspace.Editor);
        await reopened.InitializeAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => reopened.HasActivePermission);
        reopened.ActivePermission!.Respond(AgentPermissionDecision.AllowOnce);
        await HeadlessTestHelpers.WaitUntilAsync(() => !reopened.IsRunning);
        Assert.Multiple(() =>
        {
            Assert.That(decision, Is.EqualTo(AgentPermissionDecision.AllowOnce));
            Assert.That(controller.Diagnostic, Is.Null);
            Assert.That(reopened.Timeline.OfType<AgentAssistantItem>().Last().Text, Is.EqualTo("The render is in the scene."));
        });
    }

    // How that turn ends, or a question of it, shows in the main window too (#6237).
    [AvaloniaTest]
    [TestCase("completes")]
    [TestCase("fails")]
    [TestCase("asks a question")]
    public async Task WhatComesOfATurnTheAgentBeganWithItsTabClosedShowsInTheMainWindow(string outcome)
    {
        var editorNotices = new AgentTabPhase5Tests.RecordingNotifications();
        var windowNotices = new AgentTabPhase5Tests.RecordingNotifications();
        var sound = new AgentTabPhase5Tests.RecordingSound();
        await using var workspace = SupervisedWorkspace(editorNotices, windowNotices, sound);
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var bridge = workspace.Bridge;
        bridge.Failure = request => outcome == "fails" && request.IsContinuation
            ? new AgentTurnFailed(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "The provider stopped.")
            : null;
        Guid thread = await LeaveCommandRunningAsync(workspace, model, async (request, ct) =>
        {
            if (outcome == "asks a question")
                await bridge.AskQuestionAsync(request, [new AgentQuestion("style", "Which style?")], ct);
        });
        model.Dispose();
        var project = workspace.ThreadSessions.ForProject(workspace.ProjectPath);

        EndCommand(bridge, thread);
        if (outcome == "asks a question")
        {
            await HeadlessTestHelpers.WaitUntilAsync(() => project.Find(thread)?.ActiveQuestion is not null);
            Assert.That(Shown(windowNotices), Is.EqualTo(new[] { (AgentStrings.NotificationQuestion, NotificationType.Warning) }));
            project.Find(thread)!.ActiveQuestion!.Skip();
        }

        // The thread is let go once its turn has ended with nothing left to wait for.
        await HeadlessTestHelpers.WaitUntilAsync(() => project.Find(thread) is null);
        (string, NotificationType)[] expected = outcome switch
        {
            "completes" => [(AgentStrings.NotificationCompleted, NotificationType.Information)],
            "fails" => [(AgentStrings.TurnFailed, NotificationType.Error)],
            _ =>
            [
                (AgentStrings.NotificationQuestion, NotificationType.Warning),
                (AgentStrings.NotificationCompleted, NotificationType.Information)
            ]
        };
        Assert.Multiple(() =>
        {
            Assert.That(workspace.Submissions.Select(item => item.Editor), Is.EqualTo(new[] { workspace.Editor, null }));
            Assert.That(Shown(windowNotices), Is.EqualTo(expected));
            Assert.That(Shown(editorNotices),
                Is.EqualTo(new[] { (AgentStrings.NotificationCompleted, NotificationType.Information) }));
            Assert.That(sound.Count, Is.EqualTo(1 + expected.Length));
        });
    }

    // With the tab still open, though not looked at, its editor shows what the agent does by itself, and only its editor.
    [AvaloniaTest]
    public async Task WithItsTabOpenTheEditorAloneShowsWhatTheAgentDoesByItself()
    {
        var editorNotices = new AgentTabPhase5Tests.RecordingNotifications();
        var windowNotices = new AgentTabPhase5Tests.RecordingNotifications();
        var sound = new AgentTabPhase5Tests.RecordingSound();
        await using var workspace = SupervisedWorkspace(editorNotices, windowNotices, sound);
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var bridge = workspace.Bridge;
        Guid thread = await LeaveCommandRunningAsync(workspace, model,
            (request, ct) => bridge.AskPermissionAsync(request, "place_media", "beutl", ct));

        EndCommand(bridge, thread);
        await HeadlessTestHelpers.WaitUntilAsync(() => model.HasActivePermission);
        model.ActivePermission!.Respond(AgentPermissionDecision.AllowOnce);
        await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsRunning);
        Assert.Multiple(() =>
        {
            Assert.That(Shown(editorNotices), Is.EqualTo(new[]
            {
                (AgentStrings.NotificationCompleted, NotificationType.Information),
                (AgentStrings.NotificationApproval, NotificationType.Warning),
                (AgentStrings.NotificationCompleted, NotificationType.Information)
            }));
            Assert.That(windowNotices.Items, Is.Empty);
            Assert.That(sound.Count, Is.EqualTo(3));
        });
    }

    [AvaloniaTest]
    public async Task WithNotificationsOffWhatTheAgentDoesByItselfNeitherShowsNorSounds()
    {
        var editorNotices = new AgentTabPhase5Tests.RecordingNotifications();
        var windowNotices = new AgentTabPhase5Tests.RecordingNotifications();
        var sound = new AgentTabPhase5Tests.RecordingSound();
        await using var workspace = SupervisedWorkspace(editorNotices, windowNotices, sound);
        workspace.EnableNotifications = false;
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var bridge = workspace.Bridge;
        Guid thread = await LeaveCommandRunningAsync(workspace, model,
            (request, ct) => bridge.AskPermissionAsync(request, "place_media", "beutl", ct));
        model.Dispose();
        var project = workspace.ThreadSessions.ForProject(workspace.ProjectPath);

        EndCommand(bridge, thread);
        await HeadlessTestHelpers.WaitUntilAsync(() => project.Find(thread)?.ActivePermission is not null);
        project.Find(thread)!.ActivePermission!.Respond(AgentPermissionDecision.AllowOnce);
        // Both the request and the end of the turn have passed.
        await HeadlessTestHelpers.WaitUntilAsync(() => project.Find(thread) is null);
        Assert.Multiple(() =>
        {
            Assert.That(windowNotices.Items, Is.Empty);
            Assert.That(editorNotices.Items, Is.Empty);
            Assert.That(sound.Count, Is.Zero);
        });
    }

    // An editor and the main window, each with notifications of its own, for an agent that asks before it uses tools.
    private static AgentTabTestWorkspace SupervisedWorkspace(INotificationService editorNotices,
        INotificationService windowNotices, IAgentNotificationSoundPlayer sound)
    {
        var editor = new Mock<IEditorContext>();
        editor.Setup(context => context.GetService(typeof(INotificationService))).Returns(editorNotices);
        return new AgentTabTestWorkspace(sound)
        {
            Editor = editor.Object,
            DefaultPermissionMode = AgentPermissionMode.Supervised,
            WindowNotifications = windowNotices
        };
    }

    // Sends a message in the tab, whose turn leaves a command running, and returns its thread. The turn that the agent
    // begins by itself once the command has ended runs continuation.
    private static async Task<Guid> LeaveCommandRunningAsync(AgentTabTestWorkspace workspace, AgentTabViewModel model,
        Func<AgentTurnRequest, CancellationToken, Task> continuation)
    {
        var bridge = workspace.Bridge;
        bridge.Script = async (request, ct) =>
        {
            if (!request.IsContinuation)
            {
                LeaveRunning(bridge, request);
                return;
            }

            bridge.Emit(Work(request.ThreadId));
            await continuation(request, ct);
        };
        model.Prompt = "Render the intro and place it.";
        await model.SendAsync().WaitAsync(s_timeout);
        await HeadlessTestHelpers.WaitUntilAsync(() => model.HasBackgroundWork);
        return model.SelectedThread!.Id;
    }

    // The command ends, after which the agent goes on by itself.
    private static void EndCommand(AgentTabTestBridge bridge, Guid thread) => bridge.Emit(Work(thread, waitsForTurn: true));

    private static IEnumerable<(string, NotificationType)> Shown(AgentTabPhase5Tests.RecordingNotifications notifications)
        => notifications.Items.Select(item => (item.Title, item.Type));

    private static void LeaveRunning(AgentTabTestBridge bridge, AgentTurnRequest request)
    {
        bridge.Emit(new AgentToolCallStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "render", "Bash",
            IsBackground: true, BackgroundTitle: "Render the intro"));
        bridge.Emit(Work(request.ThreadId, [new AgentBackgroundCall(request.TurnId, "render")]));
    }

    private static AgentBackgroundWorkChanged Work(Guid thread, AgentBackgroundCall[]? running = null, bool waitsForTurn = false)
        => new(thread, null, DateTimeOffset.UtcNow, running ?? [], waitsForTurn);

    private static AgentAssistantMessageCompleted Says(AgentTurnRequest request, string text)
        => new(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, text, Guid.NewGuid().ToString());

    private static void Capture(Control view, string name)
    {
        FrameClock.SkipMotion(TopLevel.GetTopLevel(view)!);
        HeadlessTestHelpers.Render(8);
        HeadlessCapture.SaveIfRequested(view, string.Empty, name);
    }
}
