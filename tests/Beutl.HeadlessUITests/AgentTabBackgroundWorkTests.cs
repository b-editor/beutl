using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Language;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// What outlives a turn: the commands that an agent left in the background, and what it does by itself once they end.
public sealed class AgentTabBackgroundWorkTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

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
                Assert.That(
                    await bridge.AskPermissionAsync(request, "place_media", "beutl", ct),
                    Is.EqualTo(AgentPermissionDecision.AllowOnce)
                );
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
                Assert.That(
                    (command.IsInProgress, command.CanStop),
                    Is.EqualTo((true, true)),
                    "It goes on, and can be stopped by itself."
                );
            });
            Capture(view, "background-between-turns");

            Guid thread = model.SelectedThread!.Id;
            bridge.Emit(
                new AgentToolCallCompleted(
                    thread,
                    first,
                    DateTimeOffset.UtcNow,
                    "render",
                    AgentToolStatus.Completed,
                    [new AgentToolOutput("text", "Rendered 120 frames")]
                )
            );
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
                Assert.That(
                    model.DisplayTimeline.OfType<AgentTimelineDividerItem>().Single().Text,
                    Is.EqualTo(AgentStrings.ContinuedAfterBackgroundWork)
                );
                Assert.That(
                    answers.Select(item => (item.Text, item.IsFinalTurnResponse, item.CanRetry)),
                    Is.EqualTo(
                        new[]
                        {
                            ("I will place the intro when its render is done.", true, true),
                            ("The render is in the scene.", true, false),
                        }
                    ),
                    "No message began the second turn, so there is none to send again."
                );
                Assert.That(workspace.Submissions.Select(item => item.Editor), Is.All.SameAs(workspace.Editor));
                Assert.That(model.HasBackgroundWork, Is.False);
            });
            Capture(view, "background-went-on");

            // Read back from the disk, the thread shows the same.
            var transcript = new AgentThreadTimeline();
            transcript.Restore(await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, thread));
            Assert.That(
                transcript.Items.OfType<AgentToolItem>().Single(item => item.ToolCallId == "render").IsSuccessful,
                Is.True
            );
            Assert.That(
                transcript.Items.OfType<AgentAssistantItem>().Select(item => (item.Text, item.CanRetry)),
                Is.EqualTo(answers.Select(item => (item.Text, item.CanRetry)))
            );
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
        Assert.That(
            (command.IsInProgress, command.CanStop),
            Is.EqualTo((true, true)),
            "Stopping the turn leaves the command alone."
        );

        model.Prompt = "Add a title.";
        await model.SendAsync().WaitAsync(s_timeout);
        Assert.That(
            model.BackgroundCommands.Items,
            Is.EqualTo(new[] { command }),
            "The bar of the next turn still shows it."
        );

        var stopped = new List<(Guid, string)>();
        bridge.StopTask = (thread, turn, call) =>
        {
            stopped.Add((turn, call));
            bridge.Emit(
                new AgentToolCallCompleted(thread, turn, DateTimeOffset.UtcNow, call, AgentToolStatus.Cancelled)
            );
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
        Guid thread = Guid.NewGuid(),
            first = Guid.NewGuid(),
            second = Guid.NewGuid();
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
            Assert.That(
                (tools["encode"].IsInProgress, tools["encode"].CanStop),
                Is.EqualTo((false, false)),
                "It ended with an earlier session."
            );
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

    private static void LeaveRunning(AgentTabTestBridge bridge, AgentTurnRequest request)
    {
        bridge.Emit(
            new AgentToolCallStarted(
                request.ThreadId,
                request.TurnId,
                DateTimeOffset.UtcNow,
                "render",
                "Bash",
                IsBackground: true,
                BackgroundTitle: "Render the intro"
            )
        );
        bridge.Emit(Work(request.ThreadId, [new AgentBackgroundCall(request.TurnId, "render")]));
    }

    private static AgentBackgroundWorkChanged Work(
        Guid thread,
        AgentBackgroundCall[]? running = null,
        bool waitsForTurn = false
    ) => new(thread, null, DateTimeOffset.UtcNow, running ?? [], waitsForTurn);

    private static AgentAssistantMessageCompleted Says(AgentTurnRequest request, string text) =>
        new(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, text, Guid.NewGuid().ToString());

    private static void Capture(Control view, string name)
    {
        FrameClock.SkipMotion(TopLevel.GetTopLevel(view)!);
        HeadlessTestHelpers.Render(8);
        HeadlessCapture.SaveIfRequested(view, string.Empty, name);
    }
}
