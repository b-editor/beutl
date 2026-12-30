using System.Reactive.Disposables;
using System.Text.Json;
using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.HeadlessUITests.ComputerExports;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.RemoteControl.Tests;
using Beutl.Services;
using Beutl.Services.ComputerExports;
using Beutl.Services.OtherComputers;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Moq;

namespace Beutl.HeadlessUITests.ProjectSync;

// A project of another computer with the real host on that computer: its window, its agents with a script in place of a model, and what it
// tells of them. The other side is the Agent tab of the computer that uses the project.
[TestFixture, NonParallelizable]
public sealed class OtherProjectHostTests
{
    private string _directory = null!;
    private Harness _computers = null!;

    // The tab in the window of the studio, and the one on the laptop.
    private AgentTabViewModel There => _computers.There;

    private AgentTabViewModel Here => _computers.Here;

    [SetUp]
    public async Task SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "beutl-other-project", Guid.NewGuid().ToString("N"));
        _computers = await Harness.StartAsync(_directory);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _computers.DisposeAsync();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    // What the user reads in a conversation. The text of an answer comes in pieces, and a tool call changes while it runs.
    private static string[] Read(AgentTabViewModel tab) =>
    [
        .. tab.Timeline.Select(item => item switch
        {
            AgentUserItem user => $"> {user.Text}",
            AgentAssistantItem answer => answer.Text,
            AgentToolItem tool => $"[{tool.ToolName}: {tool.Output}]",
            AgentPermissionItem permission => $"({permission.ResolutionText})",
            AgentQuestionItem question => $"({question.ResolutionText})",
            _ => "",
        }).Where(text => text.Length > 0),
    ];

    private async Task UntilSameAsync()
    {
        try
        {
            await HeadlessTestHelpers.WaitUntilAsync(() => !Here.IsRunning && !There.IsRunning && Read(Here).SequenceEqual(Read(There)), TestLimits.Hang);
        }
        catch (TimeoutException)
        {
            Assert.That(Read(Here), Is.EqualTo(Read(There)));
            Assert.That((Here.IsRunning, There.IsRunning), Is.EqualTo((false, false)));
        }
    }

    private static Task UntilAsync(Func<bool> condition, string message) => HeadlessTestHelpers.WaitUntilAsync(condition, TestLimits.Hang, message);

    // Selects the thread that the other tab shows.
    private static async Task FollowAsync(AgentTabViewModel tab, Guid thread)
    {
        await tab.RefreshThreadsAsync();
        await tab.SelectThreadAsync(tab.Threads.Single(known => known.Id == thread));
    }

    private void Answer(AgentTurnRequest request, params string[] pieces)
    {
        (Guid thread, Guid turn, _, _) = request;
        foreach (string piece in pieces) _computers.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, DateTimeOffset.UtcNow, piece, "answer"));
        _computers.Bridge.Emit(new AgentAssistantMessageCompleted(thread, turn, DateTimeOffset.UtcNow, string.Concat(pieces), "answer"));
    }

    [AvaloniaTest]
    public async Task What_follows_a_turn_over_there_shows_here()
    {
        IProperty<bool> suggests = TestShell.Configuration.AiAgentConfig.SuggestNextMessage;
        using var _ = Disposable.Create(() => suggests.Value = false);
        suggests.Value = true;
        _computers.Bridge.Script = (request, _) =>
        {
            Answer(request, $"Answer to {request.Text}");
            return Task.CompletedTask;
        };
        There.Prompt = "First";
        await There.SendAsync().WaitAsync(TestLimits.Hang);
        Guid thread = There.SelectedThreadId!.Value;
        await FollowAsync(Here, thread);
        await UntilSameAsync();

        _computers.Bridge.Script = (request, _) =>
        {
            _computers.Bridge.Emit(new AgentToolCallStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "render", "Bash",
                IsBackground: true, BackgroundTitle: "Render the intro"));
            _computers.Bridge.Emit(new AgentBackgroundWorkChanged(request.ThreadId, null, DateTimeOffset.UtcNow,
                [new AgentBackgroundCall(request.TurnId, "render")], WaitsForTurn: false));
            Answer(request, "It renders.");
            _computers.Bridge.Emit(new AgentNextMessagePredicted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "Play it"));
            return Task.CompletedTask;
        };
        There.Prompt = "Render the clip";
        await There.SendAsync().WaitAsync(TestLimits.Hang);

        await UntilAsync(() => Here.BackgroundCommands.IsRunning, "The command does not show here.");
        await UntilAsync(() => Here.PredictedMessage == "Play it", "The next message is not offered here.");
        await UntilAsync(() => !Here.IsRunning, "The turn does not end here.");
        Assert.Multiple(() =>
        {
            Assert.That(Here.HasBackgroundWork, Is.True);
            Assert.That(Here.BackgroundCommands.Items.Single().IsInProgress, Is.True);
            Assert.That(Here.BackgroundCommands.Items.Single().CanStop, Is.True, "The command can be stopped after its turn.");
        });
    }

    [AvaloniaTest]
    public async Task What_follows_a_turn_over_there_shows_when_the_thread_is_opened_later()
    {
        IProperty<bool> suggests = TestShell.Configuration.AiAgentConfig.SuggestNextMessage;
        using var _ = Disposable.Create(() => suggests.Value = false);
        suggests.Value = true;
        _computers.Bridge.Script = (request, _) =>
        {
            _computers.Bridge.Emit(new AgentToolCallStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "render", "Bash",
                IsBackground: true, BackgroundTitle: "Render the intro"));
            _computers.Bridge.Emit(new AgentBackgroundWorkChanged(request.ThreadId, null, DateTimeOffset.UtcNow,
                [new AgentBackgroundCall(request.TurnId, "render")], WaitsForTurn: false));
            Answer(request, "It renders.");
            _computers.Bridge.Emit(new AgentNextMessagePredicted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "Play it"));
            return Task.CompletedTask;
        };
        There.Prompt = "Render the clip";
        await There.SendAsync().WaitAsync(TestLimits.Hang);
        Guid thread = There.SelectedThreadId!.Value;
        await FollowAsync(Here, thread);

        await UntilAsync(() => Here.BackgroundCommands.IsRunning, "The command does not show here.");
        await UntilAsync(() => Here.PredictedMessage == "Play it", "The next message is not offered here.");
        AgentToolItem command = Here.BackgroundCommands.Items.Single();
        Assert.Multiple(() =>
        {
            Assert.That(Here.HasBackgroundWork, Is.True);
            Assert.That((command.IsInProgress, command.CanStop), Is.EqualTo((true, true)));
            Assert.That(Here.IsRunning, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task A_prediction_goes_when_the_turn_is_rewound_over_there()
    {
        IProperty<bool> suggests = TestShell.Configuration.AiAgentConfig.SuggestNextMessage;
        using var _ = Disposable.Create(() => suggests.Value = false);
        suggests.Value = true;
        _computers.Bridge.Script = (request, _) =>
        {
            Answer(request, "It renders.");
            _computers.Bridge.Emit(new AgentNextMessagePredicted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "Play it"));
            return Task.CompletedTask;
        };
        There.Prompt = "Render the clip";
        await There.SendAsync().WaitAsync(TestLimits.Hang);
        Guid thread = There.SelectedThreadId!.Value;
        await FollowAsync(Here, thread);
        await UntilAsync(() => Here.PredictedMessage == "Play it", "The next message is not offered here.");
        Guid turn = There.Timeline.OfType<AgentUserItem>().Single().TurnId!.Value;

        await _computers.RewindAsync(thread, turn).WaitAsync(TestLimits.Hang);
        await UntilAsync(() => Here.PredictedMessage is null, "The next message stays after the rewind.");
    }

    [AvaloniaTest]
    public async Task The_stop_button_here_stops_the_command_over_there()
    {
        _computers.Bridge.Script = (request, _) =>
        {
            _computers.Bridge.Emit(new AgentToolCallStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "render", "Bash",
                IsBackground: true, BackgroundTitle: "Render the intro"));
            _computers.Bridge.Emit(new AgentBackgroundWorkChanged(request.ThreadId, null, DateTimeOffset.UtcNow,
                [new AgentBackgroundCall(request.TurnId, "render")], WaitsForTurn: false));
            Answer(request, "It renders.");
            return Task.CompletedTask;
        };
        There.Prompt = "Render the clip";
        await There.SendAsync().WaitAsync(TestLimits.Hang);
        Guid thread = There.SelectedThreadId!.Value;
        await FollowAsync(Here, thread);
        await UntilAsync(() => Here.BackgroundCommands.IsRunning, "The command does not show here.");
        AgentToolItem command = Here.BackgroundCommands.Items.Single();
        Guid turn = command.TurnId!.Value;

        var stopped = new TaskCompletionSource<(Guid Thread, Guid Turn, string ToolCall)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _computers.Bridge.StopTask = (stoppedThread, stoppedTurn, toolCall) =>
        {
            stopped.TrySetResult((stoppedThread, stoppedTurn, toolCall));
            _computers.Bridge.Emit(new AgentToolCallCompleted(stoppedThread, stoppedTurn, DateTimeOffset.UtcNow, toolCall, AgentToolStatus.Cancelled));
            _computers.Bridge.Emit(new AgentBackgroundWorkChanged(stoppedThread, null, DateTimeOffset.UtcNow, [], WaitsForTurn: false));
            return AgentBackgroundStopResult.Requested;
        };
        await command.StopAsync();
        (Guid Thread, Guid Turn, string ToolCall) request = await stopped.Task.WaitAsync(TestLimits.Hang);
        await UntilAsync(() => !Here.BackgroundCommands.IsRunning && !There.BackgroundCommands.IsRunning,
            "The command does not leave both tabs.");
        Assert.Multiple(() =>
        {
            Assert.That(request, Is.EqualTo((thread, turn, "render")));
            Assert.That((command.IsInProgress, command.ShowStop), Is.EqualTo((false, false)));
            Assert.That(There.BackgroundCommands.Items.All(item => !item.IsInProgress && !item.ShowStop), Is.True);
            Assert.That((Here.IsRunning, There.IsRunning), Is.EqualTo((false, false)));
        });
    }

    [AvaloniaTest]
    public async Task A_message_from_here_runs_over_there_and_both_read_the_same()
    {
        AgentPermissionDecision? decision = null;
        IReadOnlyDictionary<string, string[]>? answers = null;
        _computers.Bridge.Script = async (request, cancellationToken) =>
        {
            (Guid thread, Guid turn, _, _) = request;
            _computers.Bridge.Emit(new AgentToolCallStarted(thread, turn, DateTimeOffset.UtcNow, "1", "read_scene", "beutl"));
            _computers.Bridge.Emit(new AgentToolCallCompleted(thread, turn, DateTimeOffset.UtcNow, "1", AgentToolStatus.Completed, [new AgentToolOutput("text", "One title")]));
            decision = await _computers.Bridge.AskPermissionAsync(request, "Write a file", null, cancellationToken);
            answers = await _computers.Bridge.AskQuestionAsync(request, [new AgentQuestion("color", "Which color?", [new("Blue"), new("Red")])], cancellationToken);
            Answer(request, "The title ", "is ", "red.");
        };

        Here.Prompt = "Make the title red";
        Task sending = Here.SendAsync();
        await UntilAsync(() => Here.HasActivePermission, "Nobody here is asked for the permission.");
        await FollowAsync(There, Here.SelectedThreadId!.Value);
        await UntilAsync(() => There.HasActivePermission, "Nobody there is asked for the permission.");
        Here.ActivePermission!.Respond(AgentPermissionDecision.AllowOnce);
        await UntilAsync(() => Here.HasActiveQuestion && There.HasActiveQuestion, "Nobody is asked the question.");
        AgentQuestionItem question = Here.ActiveQuestion!;
        question.Questions[0].SelectedIndex = 1;
        question.Advance();
        await sending.WaitAsync(TestLimits.Hang);

        await UntilSameAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Read(Here)[^1], Is.EqualTo("The title is red."));
            Assert.That(Read(Here)[0], Is.EqualTo("> Make the title red"));
            Assert.That(decision, Is.EqualTo(AgentPermissionDecision.AllowOnce));
            Assert.That(answers!["color"], Is.EqualTo(new[] { "Red" }));
            Assert.That(Here.ThreadTitle, Is.EqualTo(There.ThreadTitle));
        });

        // It is also the same when both read it again. What was answered is not kept.
        Guid thread = Here.SelectedThreadId!.Value;
        foreach (AgentTabViewModel tab in new[] { Here, There })
        {
            await tab.NewThreadAsync();
            await FollowAsync(tab, thread);
        }

        await UntilSameAsync();
        Assert.That(Read(Here), Has.Length.EqualTo(5));
    }

    // The tab that has the project answers the question while both tabs show it.
    [AvaloniaTest]
    public async Task A_question_answered_there_shows_answered_here()
    {
        _computers.Bridge.Script = async (request, cancellationToken) =>
        {
            await _computers.Bridge.AskQuestionAsync(request, [new AgentQuestion("color", "Which color?", [new("Blue"), new("Red")])], cancellationToken);
            Answer(request, "Done.");
        };

        Here.Prompt = "Make the title red";
        Task sending = Here.SendAsync();
        await UntilAsync(() => Here.HasActiveQuestion, "Nobody here is asked the question.");
        await FollowAsync(There, Here.SelectedThreadId!.Value);
        await UntilAsync(() => There.HasActiveQuestion, "Nobody there is asked the question.");

        AgentQuestionItem question = There.ActiveQuestion!;
        question.Questions[0].SelectedIndex = 1;
        question.Advance();
        await sending.WaitAsync(TestLimits.Hang);
        await UntilAsync(
            () => !Here.IsRunning && !There.IsRunning && Here.Timeline.OfType<AgentQuestionItem>().Any() && There.Timeline.OfType<AgentQuestionItem>().Any(),
            "The question does not end.");

        string answered = Language.AgentStrings.Answered;
        Assert.Multiple(() =>
        {
            // The card is added once its cancelled wait returns, which can be after the text that follows it.
            Assert.That(Read(Here), Is.EquivalentTo(new[] { "> Make the title red", $"({answered})", "Done." }));
            Assert.That(Read(There), Is.EqualTo(new[] { "> Make the title red", $"({answered} · Red)", "Done." }));
            Assert.That(Here.Timeline.OfType<AgentQuestionItem>().Single().WasAnswered, Is.True);
            Assert.That(There.Timeline.OfType<AgentQuestionItem>().Single().WasAnswered, Is.True);
        });

        // Both read it the same once it is opened again, without the answers on either card.
        Guid thread = Here.SelectedThreadId!.Value;
        foreach (AgentTabViewModel tab in new[] { Here, There })
        {
            await tab.NewThreadAsync();
            await FollowAsync(tab, thread);
        }

        await UntilSameAsync();
        Assert.That(Read(Here), Is.EqualTo(new[] { "> Make the title red", $"({answered})", "Done." }));
    }

    // A caller that does not watch for permissions answered elsewhere goes on after the permission is answered over there.
    [AvaloniaTest]
    public async Task A_permission_answered_there_without_a_callback_lets_the_turn_go_on()
    {
        AgentPermissionDecision? decided = null;
        _computers.Bridge.Script = async (request, cancellationToken) =>
        {
            decided = await _computers.Bridge.AskPermissionAsync(request, "Write a file", null, cancellationToken);
            Answer(request, "Done.");
        };
        var asked = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = new AgentTurnCallbacks(
            _ => { },
            (_, token) =>
            {
                var waiting = new TaskCompletionSource<AgentPermissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
                token.Register(() =>
                {
                    cancelled.TrySetResult();
                    waiting.TrySetCanceled(token);
                });
                asked.TrySetResult(token);
                return waiting.Task;
            },
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));
        int permissionAnswersTold = 0;
        void OnTold(string method, JsonElement? parameters)
        {
            if (method == RemoteThreadMethods.Event && RemoteJson.FromElement<RemoteThreadEvents>(parameters) is { } news)
            {
                Interlocked.Add(ref permissionAnswersTold, news.Events
                    .Select(entry => entry.Event.Deserialize<AgentTimelineEvent>(AgentTimelineJson.Options))
                    .OfType<AgentPermissionResolved>()
                    .Count());
            }
        }
        string project = Path.Combine(_directory, "permission.bep");
        using var runtime = new OtherProjectAgentRuntime(_computers.Session, project);
        _computers.Session.Told += OnTold;
        try
        {
            await runtime.LoadProvidersAsync(CancellationToken.None);
            string providerId = runtime.DefaultProviderId ?? Here.SelectedProvider!.Descriptor.Id;
            AgentProviderDescriptor provider = runtime.GetProviders().Single(item => item.Id == providerId);
            AgentThreadMetadata thread = await runtime.CreateThreadAsync(project, provider, "Permission", AgentPermissionMode.Auto);
            await runtime.LoadTimelineAsync(project, thread.Id);
            Task<AgentTurnSummary> turn = runtime.RunTurnAsync(new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Ask"), callbacks, CancellationToken.None);
            await asked.Task.WaitAsync(TestLimits.Hang);
            await FollowAsync(There, thread.Id);
            await UntilAsync(() => There.HasActivePermission, "Nobody there is asked for the permission.");
            There.ActivePermission!.Respond(AgentPermissionDecision.AllowOnce);
            await cancelled.Task.WaitAsync(TestLimits.Hang);
            AgentTurnSummary summary = await turn.WaitAsync(TestLimits.Hang);
            Assert.Multiple(() =>
            {
                Assert.That(decided, Is.EqualTo(AgentPermissionDecision.AllowOnce));
                Assert.That(summary.Status, Is.EqualTo(AgentTurnStatus.Completed));
                Assert.That(permissionAnswersTold, Is.EqualTo(1), "The permission answer stopped the session's listeners.");
            });
        }
        finally
        {
            _computers.Session.Told -= OnTold;
        }
    }

    // The callback is told before the token that closes the card is cancelled, without waiting for either.
    [AvaloniaTest]
    public async Task A_question_answered_there_is_told_before_its_token_is_cancelled()
    {
        _computers.Bridge.Script = async (request, cancellationToken) =>
        {
            await _computers.Bridge.AskQuestionAsync(request, [new AgentQuestion("color", "Which color?", [new("Blue"), new("Red")])], cancellationToken);
            Answer(request, "Done.");
        };
        var asked = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken askedToken = default;
        bool told = false, cancelledAtTell = true, answersWereNull = false;
        var callbacks = new AgentTurnCallbacks(
            _ => { },
            (_, _) => Task.FromResult(AgentPermissionDecision.RejectOnce),
            (request, token) =>
            {
                askedToken = token;
                var waiting = new TaskCompletionSource<IReadOnlyDictionary<string, string[]>>(TaskCreationOptions.RunContinuationsAsynchronously);
                token.Register(() => waiting.TrySetCanceled(token));
                asked.TrySetResult(token);
                return waiting.Task;
            })
        {
            QuestionAnsweredElsewhere = (request, answers) =>
            {
                told = true;
                cancelledAtTell = askedToken.IsCancellationRequested;
                answersWereNull = answers is null;
                observed.TrySetResult();
            }
        };
        string project = Path.Combine(_directory, "order.bep");
        using var runtime = new OtherProjectAgentRuntime(_computers.Session, project);
        await runtime.LoadProvidersAsync(CancellationToken.None);
        string providerId = runtime.DefaultProviderId ?? Here.SelectedProvider!.Descriptor.Id;
        AgentProviderDescriptor provider = runtime.GetProviders().Single(item => item.Id == providerId);
        AgentThreadMetadata thread = await runtime.CreateThreadAsync(project, provider, "Question", AgentPermissionMode.Auto);
        await runtime.LoadTimelineAsync(project, thread.Id);
        Task<AgentTurnSummary> turn = runtime.RunTurnAsync(new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Ask"), callbacks, CancellationToken.None);
        await asked.Task.WaitAsync(TestLimits.Hang);
        await FollowAsync(There, thread.Id);
        await UntilAsync(() => There.HasActiveQuestion, "Nobody there is asked the question.");
        There.ActiveQuestion!.Questions[0].SelectedIndex = 0;
        There.ActiveQuestion.Advance();
        await observed.Task.WaitAsync(TestLimits.Hang);
        Assert.Multiple(() =>
        {
            Assert.That(told, Is.True);
            Assert.That(cancelledAtTell, Is.False, "The token was cancelled before the callback was told.");
            Assert.That(answersWereNull, Is.True);
        });
        await turn.WaitAsync(TestLimits.Hang);
    }

    [AvaloniaTest]
    public async Task A_turn_that_begins_over_there_is_followed_answered_and_stopped_from_here()
    {
        var asked = new TaskCompletionSource<AgentPermissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        _computers.Bridge.Script = async (request, cancellationToken) =>
        {
            if (request.Text == "First")
            {
                Answer(request, "Done.");
                return;
            }

            _computers.Bridge.Emit(new AgentAssistantTextDelta(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "I begin. ", "1"));
            asked.SetResult(await _computers.Bridge.AskPermissionAsync(request, "Write a file", null, cancellationToken));
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };
        There.Prompt = "First";
        await There.SendAsync().WaitAsync(TestLimits.Hang);
        await FollowAsync(Here, There.SelectedThreadId!.Value);
        await UntilSameAsync();

        // While the thread shows here.
        There.Prompt = "Second";
        Task sending = There.SendAsync();
        await UntilAsync(() => Here.IsRunning && Here.HasActivePermission, "The turn does not show here.");
        Here.ActivePermission!.Respond(AgentPermissionDecision.RejectOnce);
        Assert.That(await asked.Task.WaitAsync(TestLimits.Hang), Is.EqualTo(AgentPermissionDecision.RejectOnce));
        await UntilAsync(() => !There.HasActivePermission, "The question stays there.");

        // And when it is opened in the middle of a turn.
        Guid thread = Here.SelectedThreadId!.Value;
        await Here.NewThreadAsync();
        await FollowAsync(Here, thread);
        await UntilAsync(() => Here.IsRunning, "The turn does not show here.");
        await Here.StopAsync();
        await sending.WaitAsync(TestLimits.Hang);
        await UntilSameAsync();
        Assert.That(Read(Here), Does.Contain("I begin. "));
    }

    // One answer has fifty of them.
    [AvaloniaTest]
    public async Task A_long_conversation_comes_in_order()
    {
        _computers.Bridge.Script = (request, _) =>
        {
            Answer(request, $"Answer to {request.Text}");
            return Task.CompletedTask;
        };
        for (int i = 0; i < 120; i++)
        {
            There.Prompt = $"{i}";
            await There.SendAsync().WaitAsync(TestLimits.Hang);
        }

        await FollowAsync(Here, There.SelectedThreadId!.Value);
        await UntilSameAsync();
        Assert.That(Read(Here).Where(text => text.StartsWith("> ", StringComparison.Ordinal)), Is.EqualTo(Enumerable.Range(0, 120).Select(i => $"> {i}")));
    }

    [AvaloniaTest]
    public async Task The_settings_of_a_thread_change_over_there_unless_its_agent_is_at_work()
    {
        _computers.Bridge.Script = async (request, cancellationToken) =>
        {
            if (request.Text == "Wait") await Task.Delay(Timeout.Infinite, cancellationToken);
            Answer(request, "Done.");
        };
        Here.Prompt = "First";
        await Here.SendAsync().WaitAsync(TestLimits.Hang);
        Guid thread = Here.SelectedThreadId!.Value;
        await FollowAsync(There, thread);
        // Until both have done with the turn, as neither takes a change before that.
        await UntilSameAsync();

        await Here.SetPermissionModeAsync(Here.PermissionModes.Single(choice => choice.Mode == AgentPermissionMode.Supervised));
        await _computers.Runtime.SetModelAsync("", thread, "another", "high");
        await UntilAsync(() => There.SelectedPermissionMode.Mode == AgentPermissionMode.Supervised, "The permissions do not change there.");
        AgentThreadMetadata there = There.Threads.Single(known => known.Id == thread);
        Assert.That((there.Model, there.ReasoningEffort), Is.EqualTo(("another", "high")));

        There.Prompt = "Wait";
        Task sending = There.SendAsync();
        await UntilAsync(() => Here.IsRunning, "The turn does not show here.");
        OtherProjectException? error = await Assert.ThrowsAsync<OtherProjectException>(
            () => _computers.Runtime.SetModelAsync("", thread, null, null).WaitAsync(TestLimits.Hang));
        Assert.That(error!.Message, Is.EqualTo(Language.AgentStrings.ThreadBusy));
        await Here.StopAsync();
        await sending.WaitAsync(TestLimits.Hang);
        await UntilSameAsync();
    }

    [AvaloniaTest]
    public async Task The_timeline_follows_the_scene()
    {
        Assert.That(_computers.Session.Timeline!.Tracks, Is.Empty);
        var element = new Element { Name = { Value = "Title" } };
        element.Start.Value = MediaTime.FromSeconds(1);
        element.Length.Value = MediaTime.FromSeconds(2);
        element.ZIndex.Value = 3;
        _computers.Editor.Scene.Children.Add(element);
        await UntilAsync(() => _computers.Session.Timeline is { Tracks: [{ Index: 3, Elements: [{ Name: "Title", Start: 1, Length: 2 }] }] }, "The element does not show.");
    }

    // Whether the studio can make a stream depends on its FFmpeg, so that nothing plays here.
    [AvaloniaTest]
    public async Task The_scene_has_a_playhead_for_this_computer()
    {
        Scene scene = _computers.Editor.Scene;
        MediaTime seen = MediaTime.FromSeconds(3), length = scene.Duration.Value;
        _computers.Editor.Player.CurrentFrame.Value = seen;
        var frame = MediaTime.FromFrames(1, scene.GetFrameRate());
        await using var player = new OtherProjectPlayer(_computers.Session, new OtherProjectStream(_computers.Session) { DirectServers = [] });
        await UntilAsync(() => player.Duration.Value == length, "The length is not told.");
        Assert.That(player.FrameRate.Value, Is.EqualTo(scene.GetFrameRate()));

        await player.SeekAsync(MediaTime.FromSeconds(1));
        await player.StepAsync(1);
        await player.StepAsync(1);
        await player.SetResolutionAsync(RenderScale.Half);
        RemotePlaybackState there = await _computers.Session.RequestAsync<RemotePlaybackParams, RemotePlaybackState>(
            RemotePlaybackMethods.Capability, RemotePlaybackMethods.State, new RemotePlaybackParams(_computers.Session.Project.Id), CancellationToken.None)
            .WaitAsync(TestLimits.Hang);
        Assert.Multiple(() =>
        {
            Assert.That(player.Position.Value, Is.EqualTo(MediaTime.FromSeconds(1) + frame + frame));
            Assert.That(MediaTime.FromSeconds(there.Position), Is.EqualTo(player.Position.Value));
            Assert.That(there.Resolution, Is.EqualTo(RemotePlaybackResolution.Half));
            Assert.That(_computers.Editor.Player.CurrentFrame.Value, Is.EqualTo(seen), "The studio has its own playhead.");
        });

        await player.SeekAsync(length);
        Assert.That(player.Position.Value, Is.EqualTo(length - frame));
        scene.Duration.Value = MediaTime.FromSeconds(2);
        await UntilAsync(() => player.Position.Value == MediaTime.FromSeconds(2) - frame, "The playhead is beyond the end.");
        Assert.That(player.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    // With edits that are not saved yet, and also while nobody over there has the project open.
    [AvaloniaTest]
    public async Task The_scene_is_exported_over_there([Values] bool isOpen)
    {
        TestShell.EnsureDecoder<Beutl.Media.Wave.WaveDecoderInfo>();
        string sound = ComputerExportHostTests.WriteSound(Path.Combine(_directory, "sound.wav"));
        await TestShell.AddElementAsync(
            _computers.Editor, () => new Audio.SourceSound { Source = { Value = ComputerExportHostTests.OpenSound(sound) } }, MediaTime.Zero, MediaTime.FromSeconds(1));
        string scene = _computers.Editor.Scene.Uri!.LocalPath;
        if (!isOpen)
        {
            await TestShell.WaitForAutoSavesAsync(_computers.Editor);
            await _computers.Session.DisposeAsync();
            await TestShell.Project.CloseProjectAsync();
            Assert.That(BeutlApplication.Current.Projects, Is.Empty);
        }

        await using RemoteComputerConnection connection = await _computers.ConnectAsync(
            RemoteContentMethods.Capability, RemoteComputerExportMethods.Capability, RemoteComputerExportMethods.SceneCapability);
        FrameEncoder encoder = _computers.Encoder;
        var start = new RemoteComputerExportSceneParams(
            Guid.NewGuid(), Guid.NewGuid(), new RemoteComputerExportScene(_computers.Session.Project.Id, scene, new RemoteComputerExportRange(0, 0.5)), "trip.samples",
            ComputerExportFormats.Describe(encoder, encoder.CreateController("trip.samples")));
        await connection.RequestAsync<RemoteComputerExportSceneParams, RemoteComputerExport>(
            RemoteComputerExportMethods.SceneCapability, RemoteComputerExportMethods.StartScene, start).WaitAsync(TestLimits.Hang);
        RemoteComputerExport? export = null;
        await TestLimits.UntilAsync(async () =>
        {
            export = await connection.RequestAsync<RemoteComputerExportParams, RemoteComputerExport>(
                RemoteComputerExportMethods.Capability, RemoteComputerExportMethods.Status, new RemoteComputerExportParams(start.Id)).WaitAsync(TestLimits.Hang);
            return export.State is not (RemoteComputerExportState.Waiting or RemoteComputerExportState.Running);
        });

        Assert.That(export!.State, Is.EqualTo(RemoteComputerExportState.Completed), export.Problem?.ToString());
        Assert.That(encoder.Started, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task Disconnect_over_there_ends_it()
    {
        using var notices = new NotificationCapture(TestShell.Notifications);
        await _computers.Session.DisposeAsync();
        await _computers.OpenAsync();
        Notification notice = notices.All.Single(notice => notice.Title == string.Format(Language.SyncStrings.Visit_Title, "MacBook Air"));
        notice.Actions!.Single().Callback();
        await UntilAsync(() => _computers.Session.State == OtherProjectState.Ended, "It goes on.");

        _computers.Session.Open();
        await UntilAsync(() => _computers.Session.State == OtherProjectState.Open, "It does not open again.");
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly List<Func<Task>> _ending = [];
        private readonly FakeRelay _relay = new();
        private string _directory = "";
        private AgentEditorTestWorkspace _agents = null!;
        private RemoteControlService _studio = null!;
        private RemoteDesktopHost _laptop = null!;
        private RemoteProject _project = null!;
        private OtherProjectAgentHost _host = null!;

        public AgentTabTestBridge Bridge => _agents.Bridge;

        // Of the studio.
        public FrameEncoder Encoder { get; } = new();

        // The scene that the window of the studio shows.
        public EditViewModel Editor { get; private set; } = null!;

        public AgentTabViewModel There { get; private set; } = null!;

        public OtherProjectSession Session { get; private set; } = null!;

        public AgentTabViewModel Here { get; private set; } = null!;

        // What the tab of the laptop asks the studio with.
        public IAgentRuntime Runtime => _host.Runtime;

        public static async Task<Harness> StartAsync(string directory)
        {
            var all = new Harness { _directory = directory };
            (Project project, _, all.Editor) = await TestShell.OpenNewSceneAsync("trip");
            string file = project.Uri!.LocalPath;
            ViewConfig view = TestShell.Configuration.ViewConfig;
            view.RecentProjects.Insert(0, file);
            all._ending.Add(() =>
            {
                view.RecentProjects.Remove(file);
                return Task.CompletedTask;
            });
            all._agents = new AgentEditorTestWorkspace("other-project");
            all._ending.Add(async () => await all._agents.DisposeAsync());
            all.There = all._agents.Host.CreateWorkspace(all.Editor)!;
            await all.There.InitializeAsync();

            var api = RemoteTestPhone.CreateApi();
            all._ending.Add(async () => await api.DisposeAsync());
            var sources = new AppRemoteProjectSources(
                BeutlApplication.Current, view, all._agents.Host.Runtime, TestShell.Project.Sessions.Ledger, TestShell.CreateRenderServices(),
                TestShell.Configuration.EditorConfig, api, TestShell.Configuration);
            var encoders = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
            encoders.AddExtensions(1, [all.Encoder]);
            all._studio = new RemoteControlService(
                api, TestShell.Notifications, Path.Combine(directory, "studio"), sources,
                exports: new ComputerExportServices(encoders, TestShell.FontManager, TestShell.Decoders, components: null, _ => Disposable.Empty),
                connectRelay: (key, _) => all._relay.ConnectAsync(RemoteRelayPeer.HostRole, key, "Studio PC", "Test OS"));
            all._ending.Add(async () => await all._studio.DisposeAsync());
            var store = new RemoteDeviceStore(Path.Combine(directory, "laptop"));
            all._laptop = new RemoteDesktopHost(store, new RemoteDesktopHostOptions
            {
                ConnectRelay = (key, _) => all._relay.ConnectAsync(RemoteRelayPeer.HostRole, key, "MacBook Air", "Test OS"),
                Info = new RemotePeerInfo("Beutl", "test"),
                Capabilities = [],
                SessionInitialized = _ => { },
                PeerTimeout = TestLimits.Hang,
            });
            all._ending.Add(async () => await all._laptop.DisposeAsync());
            await all._studio.UpdateCompletion;
            all._laptop.Start(allowControl: false);
            all._studio.Host.Start();
            await UntilAsync(() => all._laptop.Status == RemoteRelayStatus.Online && all._studio.Host.Status == RemoteRelayStatus.Online, "The computers are not online.");
            all._studio.Store.Link(new RemoteTrustedDevice(all._laptop.PublicKey!.Value, "MacBook Air", "macOS", DateTimeOffset.UtcNow));
            await all._studio.UpdateCompletion;
            // A change of the store stops a host whose user is signed out.
            all._studio.Host.Start();
            store.Link(new RemoteTrustedDevice(all._studio.Host.PublicKey!.Value, "Studio PC", "Windows", DateTimeOffset.UtcNow));
            await UntilAsync(() => all._laptop.OnlinePeers.Any(peer => peer.Key == all._studio.Host.PublicKey!.Value), "The laptop does not see the studio.");
            all._project = (await all._studio.Projects!.ListAsync(CancellationToken.None)).Projects.Single(listed => listed.Path == file);
            await all.OpenAsync();
            return all;
        }

        public Task<RemoteComputerConnection> ConnectAsync(params string[] capabilities)
            => _laptop.ConnectAsync(_studio.Host.PublicKey!, capabilities, null).WaitAsync(TestLimits.Hang);

        public Task RewindAsync(Guid thread, Guid turn)
            => _agents.Host.Runtime.RewindTurnAsync(_project.Path, thread, turn);

        // Also after its session has ended.
        public async Task OpenAsync()
        {
            await CloseHereAsync();
            Session = new OtherProjectSession(_laptop, _studio.Host.PublicKey!, "Studio PC", _project);
            Session.Open();
            await UntilAsync(() => Session.State == OtherProjectState.Open, $"The project does not open: {Session.Failure}");
            string path = Path.Combine(_directory, "here", "project.bep");
            var runtime = new OtherProjectAgentRuntime(Session, path);
            _host = new OtherProjectAgentHost(runtime, "Studio PC", TestShell.Configuration.AiAgentConfig, Path.Combine(_directory, "here"), soundPlayer: null, notifications: null);
            await runtime.LoadProvidersAsync(CancellationToken.None);
            Here = new AgentTabViewModel(_host, Mock.Of<Extensibility.IEditorContext>(), path);
            await Here.InitializeAsync();
        }

        private async Task CloseHereAsync()
        {
            Here?.Dispose();
            if (_host is not null) await _host.DisposeAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await CloseHereAsync();
            await Session.DisposeAsync();
            There.Dispose();
            foreach (Func<Task> end in Enumerable.Reverse(_ending)) await end();
            await _relay.DisposeAsync();
        }
    }
}
