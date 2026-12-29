using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Testing.Headless;
using Moq;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AgentTabViewModelTests
{
    // The input of a call arrives with \uXXXX escapes over the wire, and the user reads it as text.
    [Test]
    public void ShowsNonAsciiToolInputUnescaped()
    {
        using var document = System.Text.Json.JsonDocument.Parse("""{"text":"\u3053\u3093\u306b\u3061\u306f\u3000\ud83d\ude00"}""");

        using var tool = new AgentToolItem(new AgentToolCallStarted(
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "tool", "add_text", Input: document.RootElement));

        Assert.That(tool.Input, Is.EqualTo("""{"text":"こんにちは　😀"}"""));
    }

    // The names the Codex bridge reports a change of files under (codexEvents.ts and codex.ts).
    [Test]
    public void ACodexFileChangeShowsTheEditIcon()
    {
        using var tool = new AgentToolItem(new AgentToolCallStarted(
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "tool", "Codex file change"));

        Assert.That(tool.ToolIcon, Is.EqualTo(FluentIcons.Common.Icon.Edit));
    }

    [AvaloniaTest]
    public async Task StreamsTextReasoningToolsAndPlansIntoTheirTimelineItems()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var firstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = async (request, ct) =>
        {
            var (thread, turn, _, _) = request;
            var now = DateTimeOffset.UtcNow;
            workspace.Bridge.Emit(new AgentReasoningDelta(thread, turn, now, "Thinking"));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, now, "Hello", "message"));
            firstChunk.SetResult();
            await continued.Task.WaitAsync(ct);
            workspace.Bridge.Emit(new AgentToolCallUpdated(thread, turn, now, "tool", AgentToolStatus.Running));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "tool", "render_still", "beutl"));
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "tool", AgentToolStatus.Completed,
                [new AgentToolOutput("text", "Rendered")]));
            workspace.Bridge.Emit(new AgentPlanUpdated(thread, turn, now, [new AgentPlanStep("Inspect the scene", AgentPlanStepStatus.InProgress)]));
            workspace.Bridge.Emit(new AgentPlanUpdated(thread, turn, now, [new AgentPlanStep("Inspect the scene", AgentPlanStepStatus.Completed)]));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, now, " **world**", "message"));
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(thread, turn, now, "Hello **world**", "message"));
        };

        viewModel.Prompt = "Describe this frame";
        Task sending = viewModel.SendAsync();
        try
        {
            await firstChunk.Task.WaitAsync(TestLimits.Hang);
            await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.Timeline.OfType<AgentAssistantItem>().Any());
            Assert.That(viewModel.Timeline.OfType<AgentAssistantItem>().Single().Text, Is.EqualTo("Hello"));
            Assert.That(viewModel.Timeline.OfType<AgentAssistantItem>().Single().CanCopy, Is.False);
        }
        finally
        {
            continued.TrySetResult();
            await sending.WaitAsync(TestLimits.Hang);
        }
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Timeline.OfType<AgentUserItem>().Single().Text, Is.EqualTo("Describe this frame"));
            Assert.That(viewModel.Timeline.OfType<AgentAssistantItem>().Single().Text, Is.EqualTo("Hello **world**"));
            Assert.That(viewModel.Timeline.OfType<AgentAssistantItem>().Single().CanCopy, Is.True);
            Assert.That(viewModel.Timeline.OfType<AgentReasoningItem>().Single().Text, Is.EqualTo("Thinking"));
            Assert.That(viewModel.Timeline.OfType<AgentToolItem>().Single().Output, Is.EqualTo("Rendered"));
            Assert.That(viewModel.Timeline.OfType<AgentToolItem>().Single().ToolName, Is.EqualTo("render_still"));
            Assert.That(viewModel.Timeline.OfType<AgentToolItem>().Single().ServerName, Is.EqualTo("beutl"));
            Assert.That(viewModel.Timeline.OfType<AgentPlanItem>().Single().Steps.Single().IsCompleted, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task NamedPlansReplayEachLiveChangeAcrossTurns()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var store = new AgentThreadStore(workspace.Root);
        var metadata = await workspace.Runtime.CreateThreadAsync(workspace.ProjectPath, workspace.GetProviders().Single(),
            "Title plans", AgentPermissionMode.Supervised);
        var thread = metadata.Id;
        var turn = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var live = new AgentThreadTimeline();
        var replay = new AgentThreadTimeline();
        var history = new List<(AgentTimelineEvent Entry, AgentPlanUpdated[] Expected)>();
        AgentPlanItem[] Apply(AgentTimelineEvent entry, params AgentPlanUpdated[] expected)
        {
            history.Add((entry, expected));
            live.ApplyEntry(entry);
            var cards = live.Items.OfType<AgentPlanItem>().ToArray();
            Assert.That(cards.Select(p => p.Entry), Is.EqualTo(expected), $"Live event {history.Count}");
            return cards;
        }

        var first = new AgentPlanUpdated(thread, turn, now, [new("Review", AgentPlanStepStatus.Pending)], PlanId: "A");
        var second = first with { PlanId = "a", Steps = [], Markdown = "**Title**" };
        var legacy = first with { PlanId = null };
        var firstCard = Apply(first, first).Single();
        var secondCard = Apply(second, first, second)[1];
        Apply(legacy, first, second, legacy);
        Apply(legacy with { Steps = [] }, first, second);
        turn = Guid.NewGuid();
        var text = second with { PlanId = "A", TurnId = turn };
        Assert.That(Apply(text, text, second)[0], Is.SameAs(firstCard));
        var empty = first with { TurnId = turn, Steps = [] };
        Assert.That(Apply(empty, empty, second)[0], Is.SameAs(firstCard));
        var revised = second with { TurnId = turn, Markdown = "Updated" };
        Assert.That(Apply(revised, empty, revised)[1], Is.SameAs(secondCard));
        Apply(new AgentPlanRemoved(thread, turn, now, "missing"), empty, revised);
        var remove = new AgentPlanRemoved(thread, turn, now, "a");
        Apply(remove, empty);
        Apply(remove, empty);

        foreach (var (entry, expected) in history)
        {
            await store.AppendAsync(workspace.ProjectPath, entry);
            var saved = await store.ReadTimelineAsync(workspace.ProjectPath, thread);
            replay.Restore(saved);
            var restored = replay.Items.OfType<AgentPlanItem>().ToArray();
            Assert.That(restored.Select(p => (p.PlanId, p.Entry.TurnId, p.Markdown)),
                Is.EqualTo(expected.Select(p => (p.PlanId, p.TurnId, p.Markdown))), $"Replay event {saved.Count}");
            for (int i = 0; i < expected.Length; i++)
                Assert.That(restored[i].Entry.Steps, Is.EqualTo(expected[i].Steps), $"Replay event {saved.Count}, card {i}");
        }
    }

    [AvaloniaTest]
    public async Task NamedPlansStayOutsideCollapsedTurnWorkAcrossTurnsAndRestore()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        int turnNumber = 0;
        var turn2Updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishTurn2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = async (request, ct) =>
        {
            turnNumber++;
            var now = DateTimeOffset.UtcNow;
            if (turnNumber == 1)
            {
                workspace.Bridge.Emit(new AgentToolCallStarted(request.ThreadId, request.TurnId, now, "inspect", "inspect_scene", "beutl"));
                workspace.Bridge.Emit(new AgentToolCallCompleted(request.ThreadId, request.TurnId, now, "inspect", AgentToolStatus.Completed));
                workspace.Bridge.Emit(new AgentPlanUpdated(request.ThreadId, request.TurnId, now,
                    [new("Review the opening frame", AgentPlanStepStatus.Completed),
                     new("Set the title fade", AgentPlanStepStatus.InProgress)], PlanId: "edit"));
                workspace.Bridge.Emit(new AgentPlanUpdated(request.ThreadId, request.TurnId, now,
                    [new("Legacy turn step", AgentPlanStepStatus.Completed)]));
                workspace.Bridge.Emit(new AgentToolCallStarted(request.ThreadId, request.TurnId, now, "render", "render_still", "beutl"));
                workspace.Bridge.Emit(new AgentToolCallCompleted(request.ThreadId, request.TurnId, now, "render", AgentToolStatus.Completed));
                workspace.Bridge.Emit(new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, now, "Drafted the plan."));
            }
            else if (turnNumber == 2)
            {
                workspace.Bridge.Emit(new AgentToolCallStarted(request.ThreadId, request.TurnId, now, "apply", "apply_fade", "beutl"));
                workspace.Bridge.Emit(new AgentToolCallCompleted(request.ThreadId, request.TurnId, now, "apply", AgentToolStatus.Completed));
                workspace.Bridge.Emit(new AgentPlanUpdated(request.ThreadId, request.TurnId, now,
                    [new("Review the opening frame", AgentPlanStepStatus.Completed),
                     new("Set the title fade", AgentPlanStepStatus.Completed)], PlanId: "edit"));
                turn2Updated.SetResult();
                await finishTurn2.Task.WaitAsync(ct);
                workspace.Bridge.Emit(new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, now, "Applied the fade."));
            }
            else
            {
                workspace.Bridge.Emit(new AgentPlanRemoved(request.ThreadId, request.TurnId, now, "edit"));
                workspace.Bridge.Emit(new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, now, "Cleared the plan."));
            }
        };

        viewModel.Prompt = "Draft the opening plan";
        await viewModel.SendAsync();

        var turn1Work = viewModel.DisplayTimeline.OfType<AgentTurnWorkItem>().Single();
        var namedPlan = viewModel.DisplayTimeline.OfType<AgentPlanItem>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(turn1Work.IsExpanded, Is.False);
            Assert.That(namedPlan.PlanId, Is.EqualTo("edit"));
            Assert.That(namedPlan.Progress, Is.EqualTo("1/2"));
            Assert.That(turn1Work.Entries.OfType<AgentPlanItem>().Select(p => p.PlanId), Is.EqualTo(new string?[] { null }));
            Assert.That(turn1Work.Entries.OfType<AgentToolItem>().Select(t => t.ToolName),
                Is.EqualTo(new[] { "inspect_scene", "render_still" }));
            Assert.That(viewModel.DisplayTimeline.IndexOf(namedPlan), Is.GreaterThan(viewModel.DisplayTimeline.IndexOf(turn1Work)));
        });

        viewModel.Prompt = "Apply the fade";
        Task turn2 = viewModel.SendAsync();
        try
        {
            await turn2Updated.Task.WaitAsync(TestLimits.Hang);
            await HeadlessTestHelpers.WaitUntilAsync(() => namedPlan.Progress == "2/2");
            Assert.Multiple(() =>
            {
                Assert.That(turn1Work.IsExpanded, Is.False);
                Assert.That(viewModel.DisplayTimeline.OfType<AgentPlanItem>().Single(), Is.SameAs(namedPlan));
                Assert.That(namedPlan.Progress, Is.EqualTo("2/2"));
            });
        }
        finally
        {
            finishTurn2.TrySetResult();
            await turn2.WaitAsync(TestLimits.Hang);
        }

        AssertMultiTurnDisplay(viewModel);

        using var reopened = workspace.CreateWorkspace(workspace.Editor);
        await reopened.InitializeAsync();
        AssertMultiTurnDisplay(reopened);

        viewModel.Prompt = "Remove the plan";
        await viewModel.SendAsync();
        Assert.That(viewModel.DisplayTimeline.OfType<AgentPlanItem>(), Is.Empty);
        Assert.That(viewModel.Timeline.OfType<AgentPlanItem>().Where(p => p.PlanId is not null), Is.Empty);

        using var reopenedAfterRemove = workspace.CreateWorkspace(workspace.Editor);
        await reopenedAfterRemove.InitializeAsync();
        Assert.That(reopenedAfterRemove.DisplayTimeline.OfType<AgentPlanItem>(), Is.Empty);

        static void AssertMultiTurnDisplay(AgentTabViewModel model)
        {
            var works = model.DisplayTimeline.OfType<AgentTurnWorkItem>().ToArray();
            var topLevelPlan = model.DisplayTimeline.OfType<AgentPlanItem>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(works, Has.Length.EqualTo(2));
                Assert.That(works.Select(w => w.IsExpanded), Is.EqualTo(new[] { false, false }));
                Assert.That(works[0].Entries.OfType<AgentPlanItem>().Select(p => p.PlanId), Is.EqualTo(new string?[] { null }));
                Assert.That(works[0].Entries.OfType<AgentToolItem>().Select(t => t.ToolName),
                    Is.EqualTo(new[] { "inspect_scene", "render_still" }));
                Assert.That(works[1].Entries.OfType<AgentPlanItem>(), Is.Empty);
                Assert.That(topLevelPlan.PlanId, Is.EqualTo("edit"));
                Assert.That(topLevelPlan.Progress, Is.EqualTo("2/2"));
                Assert.That(model.DisplayTimeline.IndexOf(topLevelPlan), Is.GreaterThan(model.DisplayTimeline.IndexOf(works[0])));
                Assert.That(model.DisplayTimeline.IndexOf(topLevelPlan), Is.LessThan(model.DisplayTimeline.IndexOf(works[1])));
            });
        }
    }

    [AvaloniaTest]
    public async Task APlanGoesAwayWithItsLastStep()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var given = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = async (request, ct) =>
        {
            void Plan(params string[] steps) => workspace.Bridge.Emit(new AgentPlanUpdated(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow,
                [.. steps.Select(step => new AgentPlanStep(step, AgentPlanStepStatus.Pending))]));
            Plan();
            Plan("Trim the intro", "Add the title");
            await given.Task.WaitAsync(ct);
            Plan();
        };
        viewModel.Prompt = "Make a teaser";
        Task sending = viewModel.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.Timeline.OfType<AgentPlanItem>().Any());
        Assert.That(viewModel.Timeline.OfType<AgentPlanItem>().Single().Steps, Has.Count.EqualTo(2));
        given.SetResult();
        await sending.WaitAsync(TestLimits.Hang);
        Assert.That(viewModel.Timeline.OfType<AgentPlanItem>(), Is.Empty);
    }

    // The provider echoes a message once its session is open. What it echoes is the message that shows already.
    [AvaloniaTest]
    public async Task ShowsAMessageFromWhenItIsSent()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.SessionOpening = opening.Task;

        viewModel.Prompt = "Trim the intro";
        Task sending = viewModel.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => workspace.Bridge.OpenedSession is not null);
        AgentUserItem message = viewModel.Timeline.OfType<AgentUserItem>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(message.Text, Is.EqualTo("Trim the intro"));
            Assert.That(viewModel.ShowEmptyState, Is.False);
            Assert.That(viewModel.DisplayTimeline.First(), Is.SameAs(message));
            Assert.That(viewModel.DisplayTimeline.Last(), Is.InstanceOf<AgentLiveStatusItem>());
        });

        opening.SetResult();
        await sending.WaitAsync(TestLimits.Hang);
        Assert.That(viewModel.Timeline.OfType<AgentUserItem>().Single(), Is.SameAs(message));
        Assert.That(viewModel.DisplayTimeline, Has.None.InstanceOf<AgentLiveStatusItem>());
    }

    [AvaloniaTest]
    public async Task TakesAMessageBackIntoTheQueueWhoseTurnDoesNotStart()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.SessionOpening = opening.Task;

        viewModel.Prompt = "Trim the intro";
        Task sending = viewModel.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.Timeline.OfType<AgentUserItem>().Any());
        Assert.That(viewModel.QueuedMessages, Is.Empty);

        opening.SetException(new IOException("The provider did not answer."));
        await sending.WaitAsync(TestLimits.Hang);
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Timeline.OfType<AgentUserItem>(), Is.Empty);
            Assert.That(viewModel.QueuedMessages.Single().Text, Is.EqualTo("Trim the intro"));
        });
    }

    [AvaloniaTest]
    public async Task ReopeningAnEndedTurnShowsWhatItsStreamShowedFromAJoinedTranscript()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        workspace.Bridge.Script = (request, _) =>
        {
            var (thread, turn, _, _) = request;
            var t = DateTimeOffset.UtcNow;
            workspace.Bridge.Emit(new AgentReasoningDelta(thread, turn, t, "Checking "));
            workspace.Bridge.Emit(new AgentReasoningDelta(thread, turn, t.AddSeconds(1), "the cut"));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, t.AddSeconds(3), "Trimmed ", "first"));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, t.AddSeconds(4), "the intro.", "first"));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, t.AddSeconds(5), "agent", "Agent", Subagent: new("reviewer", "Review")));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, t.AddSeconds(6), "Looks ", "child", "agent"));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, t.AddSeconds(7), "good", "child", "agent"));
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(thread, turn, t.AddSeconds(8), "Looks good", "child", "agent"));
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, t.AddSeconds(9), "agent", AgentToolStatus.Completed));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, t.AddSeconds(10), " Done", "first"));
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(thread, turn, t.AddSeconds(11), "Trimmed the intro. Done", "first"));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, t.AddSeconds(12), "Next, ", "second"));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, t.AddSeconds(13), "the outro", "second"));
            return Task.CompletedTask;
        };
        viewModel.Prompt = "Trim the intro";
        await viewModel.SendAsync();

        var saved = await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, viewModel.SelectedThread!.Id);
        Assert.That(saved.OfType<AgentReasoningDelta>().Select(entry => entry.Text), Is.EqualTo(new[] { "Checking the cut" }));
        Assert.That(saved.OfType<AgentAssistantTextDelta>().Select(entry => entry.Text), Is.EqualTo(new[] { "Trimmed the intro.", "Next, the outro" }));
        using var reopened = workspace.CreateWorkspace(workspace.Editor);
        await reopened.InitializeAsync();
        Assert.That(Describe(reopened), Is.EqualTo(Describe(viewModel)));

        static string[] Describe(AgentTabViewModel model) => [.. model.Timeline.Select(item => item switch
        {
            AgentUserItem user => $"user {user.Text}",
            AgentReasoningItem reasoning => $"reasoning {reasoning.Text} ({reasoning.Summary})",
            AgentAssistantItem assistant => $"assistant {assistant.Text} copy={assistant.CanCopy}",
            AgentToolItem tool => $"tool {tool.ToolName} {tool.WorkPreview} "
                + string.Join(" | ", tool.Children.OfType<AgentAssistantItem>().Select(child => child.Text)),
            _ => item.GetType().Name
        })];
    }

    [AvaloniaTest]
    public async Task OnlyPromptsForInteractivePermissionsAndSubmitsOptionAndTextAnswers()
    {
        await using var workspace = new AgentTabTestWorkspace { DefaultPermissionMode = AgentPermissionMode.Supervised };
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var decisions = new List<AgentPermissionDecision>();
        IReadOnlyDictionary<string, string[]>? answers = null;
        workspace.Bridge.Script = async (request, ct) =>
        {
            decisions.Add(await workspace.Bridge.AskPermissionAsync(request, "Write a file", null, ct));
            decisions.Add(await workspace.Bridge.AskPermissionAsync(request, "Write a file", null, ct));
            answers = await workspace.Bridge.AskQuestionAsync(request,
                [new AgentQuestion("color", "Which color?", [new("Blue"), new("Red")]), new AgentQuestion("label", "Name?"),
                 new AgentQuestion("secret", "Secret?", IsSecret: true)], ct);
        };

        viewModel.Prompt = "Prepare a title card";
        Task sending = viewModel.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.HasActivePermission);
        var card = viewModel.ActivePermission!;
        Assert.That(card.ToolName, Is.EqualTo("Write a file"));
        Assert.That(viewModel.Timeline.OfType<AgentPermissionItem>(), Is.Empty);
        card.Respond(AgentPermissionDecision.AllowAlways);

        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.HasActiveQuestion);
        var question = viewModel.ActiveQuestion!;
        Assert.That(viewModel.Timeline.OfType<AgentQuestionItem>(), Is.Empty);
        Assert.That(viewModel.ShowComposer, Is.False);
        question.Advance();
        Assert.That(question.CanAdvance, Is.False);
        question.Questions[1].Text = "Opening";
        question.Advance();
        question.Questions[2].Text = "secret-value";
        question.Advance();
        await sending.WaitAsync(TestLimits.Hang);

        Assert.Multiple(() =>
        {
            Assert.That(decisions, Is.EqualTo(new[]
            {
                AgentPermissionDecision.AllowAlways, AgentPermissionDecision.AllowAlways
            }));
            Assert.That(viewModel.ActivePermission, Is.Null);
            Assert.That(viewModel.HasActivePermission, Is.False);
            Assert.That(viewModel.Timeline.OfType<AgentPermissionItem>().Single(), Is.SameAs(card));
            Assert.That(card.IsPending, Is.False);
            Assert.That(card.ResolutionText, Is.EqualTo($"{AgentStrings.AllowAlways} · Write a file"));
            Assert.That(answers!["color"], Is.EqualTo(new[] { "Blue" }));
            Assert.That(answers!["label"], Is.EqualTo(new[] { "Opening" }));
            Assert.That(answers!["secret"], Is.EqualTo(new[] { "secret-value" }));
            Assert.That(viewModel.ActiveQuestion, Is.Null);
            Assert.That(viewModel.ShowComposer, Is.True);
            Assert.That(viewModel.Timeline.OfType<AgentQuestionItem>().Single(), Is.SameAs(question));
            Assert.That(question.IsPending, Is.False);
            Assert.That(question.ResolutionText, Is.EqualTo($"{AgentStrings.Answered} · Blue, Opening"));
            Assert.That(question.Questions[2].Text, Is.Null);
        });

        using var reopened = workspace.CreateWorkspace(workspace.Editor);
        await reopened.InitializeAsync();
        Assert.That(reopened.Timeline.OfType<AgentQuestionItem>().Single().ResolutionText, Is.EqualTo(AgentStrings.Answered));
        var stored = await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, viewModel.SelectedThread!.Id);
        Assert.That(stored.OfType<AgentUserQuestionResolved>().Single().Answered, Is.True);
    }

    [AvaloniaTest]
    public void NestedToolOrder([Values(
        "tool link", "link tool",
        "first link old tool", "first link tool old", "first old link tool", "first tool old link",
        "link ordinary tool other", "link tool ordinary other", "link cycle tool", "link tool cycle")] string order)
    {
        var thread = Guid.NewGuid();
        var turn = Guid.NewGuid();
        var root = new AgentToolCallStarted(thread, turn, DateTimeOffset.UtcNow, "root", "Subagent", Subagent: new());
        var child = root with { ToolCallId = "child", ParentToolCallId = "root" };
        var tool = child with { ToolCallId = "delegate", Subagent = null };
        List<AgentTimelineEvent> events = [root, child];
        foreach (string step in order.Split(' '))
        {
            events.Add(step switch
            {
                "first" => child with { ParentToolCallId = "old" },
                "link" => child with { ParentToolCallId = "delegate" },
                "old" => tool with { ToolCallId = "old" },
                "tool" => tool,
                "ordinary" => child with { ParentToolCallId = "other", Subagent = null },
                "other" => tool with { ToolCallId = "other" },
                "cycle" => root with { ParentToolCallId = "delegate" },
                _ => throw new InvalidOperationException()
            });
        }

        var live = new AgentThreadTimeline();
        foreach (var entry in events)
            live.ApplyEntry(entry);
        var restored = new AgentThreadTimeline();
        restored.Restore(events);
        foreach (var timeline in new[] { live, restored })
        {
            string context = $"{order} {(timeline == live ? "live" : "restored")}";
            var roots = timeline.Items.OfType<AgentToolItem>().ToArray();
            Assert.That(roots.Select(row => row.ToolCallId), Is.EqualTo(new[] { "root" }), context);
            var rows = roots.Single().Children.OfType<AgentToolItem>().ToArray();
            Assert.That(rows.Select(row => row.ToolCallId), Does.Not.Contain("child"), context);
            var parent = rows.Single(row => row.ToolCallId == "delegate");
            Assert.That(parent.Children.OfType<AgentToolItem>().Select(row => row.ToolCallId),
                Is.EqualTo(new[] { "child" }), context);
        }
    }

    [AvaloniaTest]
    public async Task AcpNestedRowsSurviveReplayAndReload()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        workspace.Bridge.Script = (request, _) =>
        {
            EmitNestedRows(workspace, request, includeActivity: true);
            var (thread, turn, _, _) = request;
            var now = DateTimeOffset.UtcNow;
            var nested = new AgentToolCallStarted(thread, turn, now, "nested", "Subagent", ParentToolCallId: "a",
                Subagent: new(), IsBackground: true);
            workspace.Bridge.Emit(nested);
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "read", "Read", ParentToolCallId: "a"));
            workspace.Bridge.Emit(nested with { ParentToolCallId = "read" });
            return Task.CompletedTask;
        };
        model.Prompt = "Review the scene";
        await model.SendAsync();

        // A second view of the workspace would share the live rows, so the thread is read again from what was stored.
        var stored = new AgentThreadTimeline();
        stored.Restore(await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, model.SelectedThread!.Id));
        Check(model.Timeline, "live");
        Check(stored.Items, "read again");

        static void Check(IReadOnlyList<AgentTimelineItemViewModel> rows, string which)
        {
            var parent = rows.OfType<AgentToolItem>().Single();
            var children = parent.Children.OfType<AgentToolItem>().ToArray();
            Assert.That(parent.Title, Is.EqualTo("Review scene"), which);
            var read = children[0].Children.OfType<AgentToolItem>().ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(read.Select(tool => tool.ToolCallId), Is.EqualTo(new[] { "read" }), which);
                Assert.That(read.Single(tool => tool.ToolCallId == "read").Children.OfType<AgentToolItem>()
                    .Select(tool => tool.ToolCallId), Is.EqualTo(new[] { "nested" }), which);
                Assert.That(children.Select(child => child.Title),
                    Is.EqualTo(new[] { "Check timing", AgentStrings.Subagent }), which);
                Assert.That(children[1].WorkKindLabel, Is.EqualTo(AgentStrings.Subagent), which);
            });
            Assert.That(children[1].IsSuccessful, Is.True, which);
            Assert.That(children[0].Children.OfType<AgentAssistantItem>().Single().Text, Is.EqualTo("Timing checked"), which);
            Assert.That(children[1].Children.OfType<AgentReasoningItem>().Single().Text, Is.EqualTo("Checking layers"), which);
            Assert.That(rows.OfType<AgentReasoningItem>(), Is.Empty, which);
            Assert.That(rows.OfType<AgentAssistantItem>().Single().Text, Is.EqualTo("Review in progress."), which);
        }
    }

    internal static void EmitNestedRows(AgentTabTestWorkspace workspace, AgentTurnRequest request, bool includeActivity)
    {
        var (thread, turn, _, _) = request;
        var now = DateTimeOffset.UtcNow;
        void Emit(AgentTimelineEvent entry) => workspace.Bridge.Emit(entry);
        var first = new AgentToolCallStarted(thread, turn, now, "a", "Subagent",
            Subagent: new("Timing", "Check timing"), IsBackground: true, BackgroundTitle: "Check timing");
        Emit(first);
        Emit(first);
        Emit(new AgentToolCallStarted(thread, turn, now, "delegate", "delegate", BackgroundTitle: "Review scene"));
        Emit(first with { ParentToolCallId = "delegate" });
        Emit(first with { ParentToolCallId = "delegate" });
        var second = first with
        {
            ToolCallId = "b",
            ParentToolCallId = "delegate",
            Subagent = new("Layers", "Check layers"),
            BackgroundTitle = "Check layers"
        };
        Emit(second);
        Emit(new AgentToolCallUpdated(thread, turn, now, "a", AgentToolStatus.Running, ParentToolCallId: "delegate"));
        if (includeActivity)
        {
            Emit(new AgentAssistantTextDelta(thread, turn, now, "Timing checked", "shared", "a"));
            Emit(new AgentReasoningDelta(thread, turn, now, "Checking layers", "b"));
            Emit(new AgentAssistantMessageCompleted(thread, turn, now, "Timing checked", "shared", "a"));
        }
        Emit(new AgentToolCallCompleted(thread, turn, now, "b", AgentToolStatus.Completed, ParentToolCallId: "delegate"));
        Emit(second with { Subagent = new(" ", ""), BackgroundTitle = "" });
        Emit(second with { Subagent = new(), BackgroundTitle = null });
        Emit(new AgentAssistantMessageCompleted(thread, turn, now, "Review in progress.", "shared"));
    }

    [AvaloniaTest]
    public async Task LateWorkOfAnAcpChildEndsItsRowInTheTurnThatHoldsIt()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var bridge = workspace.Bridge;
        Guid? first = null;
        bridge.Script = (request, _) =>
        {
            var (thread, turn, _, _) = request;
            var now = DateTimeOffset.UtcNow;
            if (first is not { } origin)
            {
                first = turn;
                bridge.Emit(new AgentToolCallStarted(thread, turn, now, "spawn", "Spawn", BackgroundTitle: "Spawn"));
                bridge.Emit(new AgentToolCallStarted(thread, turn, now, "subagent:a", "Subagent", ParentToolCallId: "spawn",
                    Subagent: new("Reviewer", "Render check"), IsBackground: true, BackgroundTitle: "Render check"));
                bridge.Emit(new AgentToolCallUpdated(thread, turn, now, "subagent:a", AgentToolStatus.Running,
                    ParentToolCallId: "spawn"));
                bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "spawn", AgentToolStatus.Completed));
                return Task.CompletedTask;
            }

            // The child goes on after its turn, and what it does reaches that turn while the next one runs.
            bridge.Emit(new AgentReasoningDelta(thread, origin, now, "Checking frames", "subagent:a"));
            bridge.Emit(new AgentAssistantTextDelta(thread, origin, now, "All frames ", "words", "subagent:a"));
            bridge.Emit(new AgentAssistantMessageCompleted(thread, origin, now, "All frames rendered.", "words", "subagent:a"));
            bridge.Emit(new AgentReasoningDelta(thread, origin, now, "Reporting", "subagent:a"));
            bridge.Emit(new AgentToolCallCompleted(thread, origin, now, "subagent:a", AgentToolStatus.Completed,
                ParentToolCallId: "spawn"));
            bridge.Emit(new AgentAssistantMessageCompleted(thread, turn, now, "Checked.", "answer"));
            return Task.CompletedTask;
        };
        model.Prompt = "Render it";
        await model.SendAsync();
        model.Prompt = "Is it done?";
        await model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => model.Timeline.OfType<AgentToolItem>()
            .SelectMany(tool => tool.Children.OfType<AgentToolItem>()).Any(child => child.IsSuccessful));

        // A second view of the workspace would share the live rows, so the thread is read again from what was stored.
        var stored = new AgentThreadTimeline();
        stored.Restore(await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, model.SelectedThread!.Id));
        Check(model.Timeline, "live");
        Check(stored.Items, "read again");

        static void Check(IReadOnlyList<AgentTimelineItemViewModel> rows, string which)
        {
            // The call of the first turn is the only one at the top level: the child is under it, not in the second turn.
            var spawn = rows.OfType<AgentToolItem>().Single();
            var child = spawn.Children.OfType<AgentToolItem>().Single();
            Assert.Multiple(() =>
            {
                Assert.That((child.Title, child.WorkKindLabel, child.IsSuccessful),
                    Is.EqualTo(("Render check", "Reviewer", true)), which);
                Assert.That(child.Children.OfType<AgentAssistantItem>().Single().Text,
                    Is.EqualTo("All frames rendered."), which);
                // Its thoughts end with its row, as the turn that would end them already has.
                Assert.That(child.Children.OfType<AgentReasoningItem>().Select(thought => thought.IsFinished),
                    Is.EqualTo(new[] { true, true }), which);
                Assert.That(rows.OfType<AgentReasoningItem>(), Is.Empty, which);
                Assert.That(rows.OfType<AgentAssistantItem>().Single().Text, Is.EqualTo("Checked."), which);
            });
        }
    }

    // The worker ends what a session that closes leaves in progress, so those rows read the same live and read again.
    [AvaloniaTest]
    public async Task RowsAnAcpSessionLeftInProgressReadTheSameAfterItEnds([Values("stop", "clear")] string how)
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var bridge = workspace.Bridge;
        Action? endRows = null;
        bool secondTurn = false;
        bridge.Script = (request, ct) =>
        {
            var (thread, turn, _, _) = request;
            var now = DateTimeOffset.UtcNow;
            if (endRows is not null)
            {
                secondTurn = true;
                // Stopping a turn closes the session, as ACP has no other way to stop it.
                ct.Register(endRows);
                return Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            AgentToolCallStarted Row(string id, string? parent)
                => new(thread, turn, now, id, "Subagent", ParentToolCallId: parent, Subagent: new(null, id), IsBackground: true);
            bridge.Emit(new AgentToolCallStarted(thread, turn, now, "spawn", "Spawn", BackgroundTitle: "Spawn"));
            bridge.Emit(Row("child", "spawn"));
            bridge.Emit(new AgentReasoningDelta(thread, turn, now, "thinking", "child"));
            bridge.Emit(Row("grandchild", "child"));
            bridge.Emit(new AgentToolCallUpdated(thread, turn, now, "grandchild", AgentToolStatus.Pending, ParentToolCallId: "child"));
            bridge.Emit(new AgentToolCallStarted(thread, turn, now, "call", "Read", ParentToolCallId: "child"));
            bridge.Emit(Row("done", "spawn"));
            bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "done", AgentToolStatus.Completed, ParentToolCallId: "spawn"));
            bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "spawn", AgentToolStatus.Completed));
            endRows = () =>
            {
                foreach (var (id, parent) in new[] { ("child", "spawn"), ("grandchild", "child"), ("call", "child") })
                {
                    bridge.Emit(new AgentToolCallCompleted(thread, turn, DateTimeOffset.UtcNow, id, AgentToolStatus.Cancelled,
                        ParentToolCallId: parent));
                }
            };
            return Task.CompletedTask;
        };
        model.Prompt = "Render it";
        await model.SendAsync();
        if (how == "stop")
        {
            model.Prompt = "And now?";
            Task run = model.SendAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() => secondTurn);
            await model.StopAsync();
            await run;
            await HeadlessTestHelpers.WaitUntilAsync(() => model.Timeline.OfType<AgentNoticeItem>().Any());
        }
        else
        {
            bridge.Closing = endRows;
            await model.ClearContextAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() => model.Timeline.OfType<AgentTimelineDividerItem>().Any());
        }

        // A second view of the workspace would share the live rows, so the thread is read again from what was stored.
        var stored = new AgentThreadTimeline();
        stored.Restore(await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, model.SelectedThread!.Id));

        (string, string)[] expected =
        [
            ("spawn", AgentStrings.Completed), ("child", AgentStrings.Stopped), ("grandchild", AgentStrings.Stopped),
            ("call", AgentStrings.Stopped), ("done", AgentStrings.Completed)
        ];
        Assert.Multiple(() =>
        {
            Assert.That(Rows(model.Timeline), Is.EquivalentTo(expected), "live");
            Assert.That(Rows(stored.Items), Is.EquivalentTo(expected), "read again");
        });

        static IEnumerable<(string, string)> Rows(IEnumerable<AgentTimelineItemViewModel> items)
            => items.SelectMany(item => item switch
            {
                AgentToolItem tool => Rows(tool.Children).Prepend((tool.ToolCallId, tool.Status)),
                AgentToolGroupItem group => Rows(group.Items),
                _ => []
            });
    }

    [AvaloniaTest]
    public async Task SubagentTimelineScopesStreamsAndReparentsLateChildrenAfterReload()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        workspace.Bridge.Script = (request, _) =>
        {
            var (thread, turn, _, _) = request;
            var now = DateTimeOffset.UtcNow;
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "read", AgentToolStatus.Completed,
                [new("text", "Read layer timings")], ParentToolCallId: "agent"));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "orphan", "Orphan", ParentToolCallId: "unknown"));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, now, "Worker output", "shared", "agent"));
            workspace.Bridge.Emit(new AgentReasoningDelta(thread, turn, now, "Worker reasoning", "agent"));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "agent", "Agent", Subagent: new("reviewer", "Inspect scene")));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "read", "read_scene", ParentToolCallId: "agent"));
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(thread, turn, now, "Parent response", "shared"));
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(thread, turn, now, "Worker output", "shared", "agent"));
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "agent", AgentToolStatus.Completed));
            return Task.CompletedTask;
        };

        viewModel.Prompt = "Review this scene";
        await viewModel.SendAsync();
        AssertHierarchy(viewModel);

        using var reopened = workspace.CreateWorkspace(workspace.Editor);
        await reopened.InitializeAsync();
        AssertHierarchy(reopened);

        static void AssertHierarchy(AgentTabViewModel model)
        {
            var agent = model.Timeline.OfType<AgentToolItem>().Single(item => item.IsSubagent);
            Assert.Multiple(() =>
            {
                Assert.That(model.Timeline.OfType<AgentToolItem>().Select(item => item.ToolName), Is.EquivalentTo(new[] { "Agent", "Orphan" }));
                Assert.That(model.Timeline.OfType<AgentAssistantItem>().Single().Text, Is.EqualTo("Parent response"));
                Assert.That(model.Timeline.OfType<AgentReasoningItem>(), Is.Empty);
                Assert.That(agent.Children.OfType<AgentAssistantItem>().Single().Text, Is.EqualTo("Worker output"));
                Assert.That(agent.Children.OfType<AgentReasoningItem>().Single().Text, Is.EqualTo("Worker reasoning"));
                Assert.That(agent.Children.OfType<AgentToolItem>().Single().Output, Is.EqualTo("Read layer timings"));
                Assert.That(agent.Title, Is.EqualTo("Inspect scene"));
                Assert.That(model.Subagents.Counter, Is.EqualTo("1/1"));
            });
        }
    }

    [AvaloniaTest]
    public async Task TasksFromTwoTabsOnlyShowTheirOwnPermissionCards()
    {
        await using var workspace = new AgentTabTestWorkspace { DefaultPermissionMode = AgentPermissionMode.Supervised };
        using var left = workspace.CreateWorkspace(workspace.Editor);
        using var right = workspace.CreateWorkspace(workspace.Editor);
        await Task.WhenAll(left.InitializeAsync(), right.InitializeAsync());
        var results = new System.Collections.Concurrent.ConcurrentDictionary<string, AgentPermissionDecision>();
        workspace.Bridge.Script = async (request, ct) =>
        {
            results[request.Text] = await workspace.Bridge.AskPermissionAsync(request, request.Text, null, ct);
        };

        left.Prompt = "First permission";
        right.Prompt = "Second permission";
        Task first = left.SendAsync();
        Task second = right.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            left.HasActivePermission && right.HasActivePermission);
        var leftCard = left.ActivePermission!;
        var rightCard = right.ActivePermission!;
        Assert.That(leftCard.ToolName, Is.EqualTo("First permission"));
        Assert.That(rightCard.ToolName, Is.EqualTo("Second permission"));
        leftCard.Respond(AgentPermissionDecision.RejectOnce);
        rightCard.Respond(AgentPermissionDecision.AllowOnce);
        await Task.WhenAll(first, second).WaitAsync(TestLimits.Hang);
        Assert.That(results["First permission"], Is.EqualTo(AgentPermissionDecision.RejectOnce));
        Assert.That(results["Second permission"], Is.EqualTo(AgentPermissionDecision.AllowOnce));
    }

    [AvaloniaTest]
    public async Task OverlappingPermissionsAreImmediatelyAvailable()
    {
        await using var workspace = new AgentTabTestWorkspace { DefaultPermissionMode = AgentPermissionMode.Supervised };
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var askNext = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentPermissionDecision[]? decisions = null;
        workspace.Bridge.Script = async (request, ct) =>
        {
            var first = workspace.Bridge.AskPermissionAsync(request, "First tool", null, ct);
            await askNext.Task.WaitAsync(ct);
            var second = workspace.Bridge.AskPermissionAsync(request, "Second tool", null, ct);
            nextRequested.SetResult();
            decisions = await Task.WhenAll(first, second);
        };

        viewModel.Prompt = "Run two tools";
        Task sending = viewModel.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.HasActivePermission);
        var firstCard = viewModel.ActivePermission!;
        Assert.That(firstCard.ToolName, Is.EqualTo("First tool"));
        askNext.SetResult();
        await nextRequested.Task.WaitAsync(TestLimits.Hang);
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.PendingPermissions.Count == 2);
        Assert.That(viewModel.ActivePermission, Is.SameAs(firstCard));
        Assert.That(viewModel.PermissionQueuePosition, Is.EqualTo("1 / 2"));
        Assert.That(viewModel.Timeline.OfType<AgentPermissionItem>(), Is.Empty);

        firstCard.Respond(AgentPermissionDecision.AllowOnce);
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.ActivePermission?.ToolName == "Second tool");
        var secondCard = viewModel.ActivePermission!;
        Assert.That(viewModel.Timeline.OfType<AgentPermissionItem>().Single(), Is.SameAs(firstCard));
        Assert.That(firstCard.IsPending, Is.False);
        secondCard.Respond(AgentPermissionDecision.RejectOnce);

        await sending.WaitAsync(TestLimits.Hang);
        Assert.That(viewModel.HasActivePermission, Is.False);
        Assert.That(viewModel.Timeline.OfType<AgentPermissionItem>(), Is.EqualTo(new[] { firstCard, secondCard }));
        Assert.That(decisions, Is.EqualTo(new[] { AgentPermissionDecision.AllowOnce, AgentPermissionDecision.RejectOnce }));
    }

    [AvaloniaTest]
    public async Task RestoresTheSelectedThreadAndCanRenameSwitchAndDeleteThreads()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var state = new JsonObject();
        using (var viewModel = workspace.CreateWorkspace(workspace.Editor))
        {
            await viewModel.InitializeAsync();
            viewModel.Prompt = "First conversation";
            await viewModel.SendAsync();
            var first = viewModel.SelectedThread!;
            await viewModel.NewThreadAsync();
            viewModel.Prompt = "Second conversation";
            await viewModel.SendAsync();
            await viewModel.SelectThreadAsync(first);
            await viewModel.RenameThreadAsync(first, "First renamed");
            viewModel.WriteToJson(state);
        }

        using var restored = workspace.CreateWorkspace(workspace.Editor);
        restored.ReadFromJson(state);
        await restored.InitializeAsync();
        Assert.That(restored.SelectedThread!.Title, Is.EqualTo("First renamed"));
        Assert.That(restored.Timeline.OfType<AgentUserItem>().Single().Text, Is.EqualTo("First conversation"));
        await restored.DeleteThreadAsync(restored.SelectedThread!);
        Assert.That(restored.Threads.Select(thread => thread.Title), Is.EqualTo(new[] { "Second conversation" }));
        Assert.That(restored.Timeline.OfType<AgentUserItem>().Single().Text, Is.EqualTo("Second conversation"));
    }

    [AvaloniaTest]
    public async Task NamesAPlaceholderThreadFromTheNextMessageButKeepsANameTheUserGave()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        viewModel.Prompt = "Hi";
        await viewModel.SendAsync();
        Assert.That(viewModel.SelectedThread!.Title, Is.EqualTo(AgentStrings.NewThread));
        Assert.That(viewModel.SelectedThread.HasPlaceholderTitle, Is.True);
        viewModel.Prompt = "Trim the opening";
        await viewModel.SendAsync();
        Assert.That(viewModel.SelectedThread!.Title, Is.EqualTo("Trim the opening"));
        Assert.That((viewModel.SelectedThread.HasPlaceholderTitle, viewModel.SelectedThread.HasAutomaticTitle), Is.EqualTo((false, true)));

        await viewModel.NewThreadAsync();
        viewModel.Prompt = "Hello";
        await viewModel.SendAsync();
        await viewModel.RenameThreadAsync(viewModel.SelectedThread!, AgentStrings.NewThread);
        viewModel.Prompt = "Add a title card";
        await viewModel.SendAsync();
        Assert.That(viewModel.SelectedThread!.Title, Is.EqualTo(AgentStrings.NewThread));
        Assert.That(viewModel.SelectedThread.HasPlaceholderTitle, Is.False);
    }

    [AvaloniaTest]
    public async Task TheAgentsNameForItsSessionTakesThePlaceOfTheFirstLineInEveryTab()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var first = workspace.CreateWorkspace(workspace.Editor);
        using var other = workspace.CreateWorkspace(workspace.Editor);
        workspace.Bridge.Script = (request, _) =>
        {
            workspace.Bridge.Emit(new AgentSessionTitleChanged(request.ThreadId, null, DateTimeOffset.UtcNow, "Kissa Mori opener"));
            return Task.CompletedTask;
        };
        await first.InitializeAsync();
        await other.InitializeAsync();
        first.Prompt = "Please make this for the shop";
        await first.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => first.ThreadTitle == "Kissa Mori opener");
        Assert.That(other.Threads.Single().Title, Is.EqualTo("Kissa Mori opener"));

        await first.RenameThreadAsync(first.SelectedThread!, "Mine");
        first.Prompt = "Go on";
        await first.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => !first.IsRunning);
        await first.RefreshThreadsAsync();
        Assert.That((first.ThreadTitle, other.Threads.Single().Title), Is.EqualTo(("Mine", "Mine")));
    }

    [AvaloniaTest]
    public async Task ATitleIsRegeneratedWhileTheTabGoesOnAndTellsWhenItCannotBe()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var first = workspace.CreateWorkspace(workspace.Editor);
        using var other = workspace.CreateWorkspace(workspace.Editor);
        await first.InitializeAsync();
        Assert.That(first.CanRegenerateTitle, Is.False);
        first.Prompt = "Please make this for the shop";
        await first.SendAsync();
        await other.InitializeAsync();

        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0;
        workspace.Bridge.Answer = _ =>
        {
            asked++;
            return answer.Task;
        };
        Task regenerating = first.RegenerateTitleAsync();
        Assert.That((first.IsRegeneratingTitle, other.IsRegeneratingTitle, other.CanRegenerateTitle, first.CanManage),
            Is.EqualTo((true, true, false, true)));
        await other.RegenerateTitleAsync();
        first.Prompt = "Go on";
        await first.SendAsync();
        Assert.That(first.Timeline.OfType<AgentUserItem>().Count(), Is.EqualTo(2));
        answer.SetResult("Kissa Mori opener");
        await regenerating;
        Assert.That((first.ThreadTitle, other.ThreadTitle, first.IsRegeneratingTitle, other.CanRegenerateTitle, asked),
            Is.EqualTo(("Kissa Mori opener", "Kissa Mori opener", false, true, 1)));

        workspace.Bridge.Answer = _ => Task.FromException<string>(new IOException("The agent did not answer."));
        await first.RegenerateTitleAsync();
        Assert.That((first.Diagnostic?.Title, first.Diagnostic?.Issue.RawMessage),
            Is.EqualTo((AgentStrings.TitleNotRegenerated, "The agent did not answer.")));
        Assert.That((first.ThreadTitle, first.CanRegenerateTitle, other.Diagnostic), Is.EqualTo(("Kissa Mori opener", true, (AgentDiagnosticItem?)null)));
    }

    [AvaloniaTest]
    public async Task TheExpectedMessageShowsWhileNothingElseIsWrittenInEachTabOfTheThread()
    {
        await using var workspace = new AgentTabTestWorkspace { SuggestNextMessage = true };
        using var first = workspace.CreateWorkspace(workspace.Editor);
        await first.InitializeAsync();
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string expected = "Now add the credits";
        workspace.Bridge.Script = (request, ct) =>
        {
            workspace.Bridge.Emit(new AgentNextMessagePredicted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, expected));
            return end.Task.WaitAsync(ct);
        };
        first.Prompt = "Cut the intro";
        Task turn = first.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => first.Controller?.PredictedMessage is not null);
        Assert.That((first.PredictedMessage, first.PromptPlaceholder), Is.EqualTo(((string?)null, AgentStrings.RunningPrompt)));
        end.SetResult();
        await turn;
        Assert.That((first.PredictedMessage, first.PromptPlaceholder), Is.EqualTo((expected, expected)));

        // A tab that opens the thread later knows it too. Both show what is written in one of them.
        using var other = workspace.CreateWorkspace(workspace.Editor);
        await other.InitializeAsync();
        Assert.That(other.PredictedMessage, Is.EqualTo(expected));
        other.Prompt = "No";
        Assert.That((other.PredictedMessage, first.PredictedMessage), Is.EqualTo(((string?)null, (string?)null)));
        other.Prompt = "";
        Assert.That((other.PredictedMessage, first.PredictedMessage), Is.EqualTo((expected, expected)));
        string file = Path.Combine(workspace.Root, "notes.txt");
        await File.WriteAllTextAsync(file, "Notes");
        await other.AddFilesAsync([file]);
        Assert.That(other.PredictedMessage, Is.Null);
        other.Attachments.Single().Remove();
        Assert.That(other.PredictedMessage, Is.EqualTo(expected));
        await first.NewThreadAsync();
        Assert.That((first.PredictedMessage, first.PromptPlaceholder), Is.EqualTo(((string?)null, AgentStrings.Prompt)));
        await first.SelectThreadAsync(other.SelectedThread!);
        Assert.That(first.PredictedMessage, Is.EqualTo(expected));
        await first.ClearContextAsync();
        Assert.That(first.PredictedMessage, Is.Null);
    }

    [AvaloniaTest]
    public async Task ReleasesAThreadControllerOnceNoTabShowsItAndItIsIdle()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var sessions = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = async (request, ct) =>
        {
            if (request.Text == "Keep working")
                await release.Task.WaitAsync(ct);
        };
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        viewModel.Prompt = "First conversation";
        await viewModel.SendAsync();
        var first = viewModel.SelectedThread!;

        await viewModel.NewThreadAsync();
        Assert.That(sessions.Find(first.Id), Is.Null);
        await viewModel.SelectThreadAsync(first);
        Assert.That(viewModel.Timeline.OfType<AgentUserItem>().Single().Text, Is.EqualTo("First conversation"));

        // A running turn keeps its controller until it ends, even with no tab showing it.
        viewModel.Prompt = "Keep working";
        Task run = viewModel.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.IsRunning);
        await viewModel.NewThreadAsync();
        Assert.That(sessions.Find(first.Id), Is.Not.Null);
        release.SetResult();
        await run.WaitAsync(TestLimits.Hang);
        await HeadlessTestHelpers.WaitUntilAsync(() => sessions.Find(first.Id) is null);
    }

    [AvaloniaTest]
    public async Task FiltersProjectThreadsAndKeepsTheSelectionWhenEditingAnotherConversation()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var codex = workspace.GetProviders().Single();
        var older = await workspace.Runtime.CreateThreadAsync(workspace.ProjectPath, codex, "Opening title", AgentPermissionMode.Supervised);
        await workspace.Runtime.CreateThreadAsync(workspace.ProjectPath, AgentProviderDescriptor.ClaudeCode, "Cutaway pass", AgentPermissionMode.Supervised);
        var newest = await workspace.Runtime.CreateThreadAsync(workspace.ProjectPath, codex, "End card", AgentPermissionMode.Supervised);
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();

        viewModel.ThreadSearch = "  OPENING  ";
        Assert.That(viewModel.FilteredThreads.Select(row => row.Thread.Id), Is.EqualTo(new[] { older.Id }));
        viewModel.ThreadSearch = "CoDeX";
        Assert.That(viewModel.FilteredThreads.Select(row => row.Thread.Id), Is.EqualTo(new[] { newest.Id, older.Id }));
        Assert.That(viewModel.RecentThreads, Has.Count.EqualTo(3));

        viewModel.ThreadSearch = "revised";
        Assert.That(viewModel.FilteredThreads, Is.Empty);
        await viewModel.RenameThreadAsync(older, "Revised opening");
        Assert.That(viewModel.FilteredThreads.Single().Thread.Title, Is.EqualTo("Revised opening"));
        Assert.That(viewModel.RecentThreads[0].Thread.Id, Is.EqualTo(older.Id));
        Assert.That(viewModel.SelectedThread?.Id, Is.EqualTo(newest.Id));

        await viewModel.DeleteThreadAsync(older);
        Assert.That(viewModel.FilteredThreads, Is.Empty);
        Assert.That(viewModel.SelectedThread?.Id, Is.EqualTo(newest.Id));
        viewModel.ThreadSearch = " ";
        Assert.That(viewModel.FilteredThreads, Has.Count.EqualTo(2));
    }

    // Each tab here stands for another session, which starts from the models the one before it stored.
    [AvaloniaTest]
    public async Task ThePickersRowsChangeOnlyWhenTheProviderReportsOtherModels()
    {
        await using var workspace = new AgentTabTestWorkspace();
        string[] efforts = ["low", "high"];
        workspace.Bridge.ModelCatalog = _ => [new("gpt-6-luna", "GPT-6 Luna", "6 Luna", "codex", [.. efforts], IsProviderDefault: true)];
        await OpenPickerAsync();

        var (stored, answered) = await OpenPickerAsync();
        Assert.That(stored.First().Model.DisplayName, Is.EqualTo("GPT-6 Luna"));
        Assert.That(answered, Is.SameAs(stored));

        efforts = ["low", "high", "max"];
        (stored, answered) = await OpenPickerAsync();
        Assert.That(stored.First().Model.ReasoningEfforts, Is.EqualTo(new[] { "low", "high" }));
        Assert.That(answered.First().Model.ReasoningEfforts, Is.EqualTo(efforts));

        async Task<(IReadOnlyList<AgentModelRow> Stored, IReadOnlyList<AgentModelRow> Answered)> OpenPickerAsync()
        {
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            workspace.Bridge.ModelListing = answer.Task;
            using var viewModel = workspace.CreateWorkspace(workspace.Editor);
            await viewModel.InitializeAsync();
            Task opening = viewModel.OpenModelPickerAsync();
            var rows = viewModel.ModelRows;
            answer.SetResult();
            await opening.WaitAsync(TestLimits.Hang);
            return (rows, viewModel.ModelRows);
        }
    }

    [AvaloniaTest]
    public async Task ADraftWithoutAModelNamesTheProvidersDefaultOnlyAfterTheProviderAnswers()
    {
        await using var workspace = new AgentTabTestWorkspace();
        workspace.Bridge.ModelCatalog = _ => [new("gpt-6-luna", "GPT-6 Luna", "6 Luna", "codex", [], IsProviderDefault: true)];
        using (var earlier = workspace.CreateWorkspace(workspace.Editor))
        {
            await earlier.InitializeAsync();
            await earlier.OpenModelPickerAsync();
        }

        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        string label = viewModel.ShortModelName;
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(AgentTabViewModel.ShortModelName))
                label = viewModel.ShortModelName;
        };
        Assert.That(label, Is.EqualTo("Codex"));

        workspace.Bridge.ModelListing = Task.FromException(new IOException("The CLI did not answer."));
        await viewModel.OpenModelPickerAsync();
        Assert.That(viewModel.ModelRows.First().Model.DisplayName, Is.EqualTo("GPT-6 Luna"));
        Assert.That(label, Is.EqualTo("Codex"));

        workspace.Bridge.ModelListing = Task.CompletedTask;
        await viewModel.OpenModelPickerAsync();
        Assert.That(label, Is.EqualTo("6 Luna"));
    }

    [AvaloniaTest]
    public async Task StarterPromptFillsAnUnsentDraft()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();

        viewModel.ApplyStarterPrompt(viewModel.StarterPrompts[0]);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Prompt, Is.EqualTo(AgentStrings.StarterReviewFramePrompt));
            Assert.That(viewModel.CanSend, Is.True);
            Assert.That(viewModel.ShowEmptyState, Is.True);
            Assert.That(viewModel.Timeline, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task StopCancelsAnOutstandingPromptAndClosesItsCard()
    {
        await using var workspace = new AgentTabTestWorkspace { DefaultPermissionMode = AgentPermissionMode.Supervised };
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        workspace.Bridge.Script = async (request, ct) =>
        {
            await workspace.Bridge.AskPermissionAsync(request, "Waiting for permission", null, ct);
        };

        viewModel.Prompt = "Stop this";
        Task sending = viewModel.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.HasActivePermission);
        var card = viewModel.ActivePermission!;
        Assert.That(viewModel.CanStop, Is.True);
        await viewModel.StopAsync();
        await sending.WaitAsync(TestLimits.Hang);
        Assert.That(viewModel.HasActivePermission, Is.False);
        Assert.That(card.IsPending, Is.False);
        Assert.That(card.ResolutionText, Is.EqualTo(AgentStrings.RequestClosed));
        Assert.That(viewModel.Timeline.OfType<AgentPermissionItem>().Single(), Is.SameAs(card));
        Assert.That(viewModel.IsRunning, Is.False);
        Assert.That(viewModel.Timeline.OfType<AgentNoticeItem>().Single().Message, Is.EqualTo(AgentStrings.TurnStopped));
    }

    [AvaloniaTest]
    public async Task DisposeDetachesWithoutClosingAnOutstandingPermission()
    {
        await using var workspace = new AgentTabTestWorkspace { DefaultPermissionMode = AgentPermissionMode.Supervised };
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        workspace.Bridge.Script = async (request, ct) =>
        {
            await workspace.Bridge.AskPermissionAsync(request, "Waiting for permission", null, ct);
        };

        viewModel.Prompt = "Run a tool";
        Task sending = viewModel.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.HasActivePermission);
        var card = viewModel.ActivePermission!;

        viewModel.Dispose();
        Assert.That(viewModel.HasActivePermission, Is.False);
        Assert.That(viewModel.Timeline, Is.Empty);
        using var reattached = workspace.CreateWorkspace(workspace.Editor);
        await reattached.InitializeAsync();
        Assert.That(reattached.ActivePermission, Is.SameAs(card));
        Assert.That(card.IsPending, Is.True);
        card.Respond(AgentPermissionDecision.AllowOnce);
        await sending.WaitAsync(TestLimits.Hang);
    }

    [AvaloniaTest]
    public async Task RestoresEditCountsAndUsesTheHostResultWhenReverting()
    {
        await using var workspace = new AgentTabTestWorkspace { TransactionCount = 2 };
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        viewModel.Prompt = "Make two edits";
        await viewModel.SendAsync();
        var thread = viewModel.SelectedThread!;
        await viewModel.NewThreadAsync();
        await viewModel.SelectThreadAsync(thread);
        var history = viewModel.Timeline.OfType<AgentHistoryItem>().Single();
        Assert.That(history.TransactionCount, Is.EqualTo(2));
        Assert.That(history.CanRevert, Is.True);

        workspace.RevertResult = AgentTurnRevertResult.HistoryChanged;
        await history.RevertAsync();
        Assert.That(history.Result, Is.EqualTo(AgentStrings.HistoryChanged));
        workspace.RevertResult = AgentTurnRevertResult.Reverted;
        await history.RevertAsync();
        Assert.That(history.Result, Is.EqualTo(AgentStrings.TurnReverted));
        Assert.That(history.CanRevert, Is.False);
    }

    [AvaloniaTest]
    public async Task NamesEachSceneATurnEditedAndTheScenesItCouldNotRevert()
    {
        await using var workspace = new AgentTabTestWorkspace
        {
            TransactionCount = 3,
            SceneEdits = [new("Opening", 2), new("End card", 1)]
        };
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        viewModel.Prompt = "Match the end card to the opening";
        await viewModel.SendAsync();
        var history = viewModel.Timeline.OfType<AgentHistoryItem>().Single();
        string scenes = string.Join(AgentStrings.SceneListSeparator,
            string.Format(CultureInfo.CurrentCulture, AgentStrings.SceneEditCount, "Opening", 2),
            string.Format(CultureInfo.CurrentCulture, AgentStrings.SceneEditCount, "End card", 1));
        Assert.That(history.Summary, Is.EqualTo(string.Format(CultureInfo.CurrentCulture, AgentStrings.TurnEditCountByScene, 3, scenes)));

        workspace.RevertResult = AgentTurnRevertResult.PartlyReverted;
        workspace.UnrevertedScenes = ["End card"];
        await history.RevertAsync();
        Assert.That(history.Result, Is.EqualTo(string.Format(CultureInfo.CurrentCulture, AgentStrings.TurnPartlyReverted, "End card")));
    }

    [AvaloniaTest]
    public async Task RechecksRevertWhenAHistoryOfAnySceneTheTurnEditedChanges()
    {
        await using var workspace = new AgentTabTestWorkspace
        {
            TransactionCount = 2,
            SceneEdits = [new("Opening", 1), new("End card", 1)]
        };
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        viewModel.Prompt = "Match the end card to the opening";
        await viewModel.SendAsync();
        var history = viewModel.Timeline.OfType<AgentHistoryItem>().Single();
        Assert.That(history.CanRevert, Is.True);

        workspace.ChangeTurnHistory(revertibleTurn: null);
        await HeadlessTestHelpers.WaitUntilAsync(() => !history.CanRevert);
        workspace.ChangeTurnHistory(history.TurnId);
        await HeadlessTestHelpers.WaitUntilAsync(() => history.CanRevert);
    }

    [AvaloniaTest]
    public async Task SendsAttachmentsWithTheCurrentContextToggleAndKeepsFollowEditsInSync()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        viewModel.FollowLiveMcpEdits = true;
        Assert.That(workspace.FollowLiveMcpEdits.Value, Is.True);
        workspace.FollowLiveMcpEdits.Value = false;
        Assert.That(viewModel.FollowLiveMcpEdits, Is.False);

        await viewModel.CaptureFrameAsync();
        await viewModel.PickFilesAsync(() => Task.FromResult<IReadOnlyList<string>>([Path.Combine(workspace.Root, "notes.txt")]));
        viewModel.Attachments.Last().Remove();
        viewModel.IncludeSceneContext = false;
        viewModel.Prompt = "Review the attachment";
        await viewModel.SendAsync();
        Assert.That(workspace.IncludedScene, Is.False);
        Assert.That(workspace.SentAttachments.Single().MediaType, Is.EqualTo("image/png"));
        Assert.That(viewModel.Attachments, Is.Empty);
    }

    [AvaloniaTest]
    public async Task KeepsAPhoneFramesLabelAndRectangleWhenAnEditedMessageRestoresItsAttachment()
    {
        await using var workspace = new AgentTabTestWorkspace();
        string path = Path.Combine(workspace.Root, "frame.jpg");
        await File.WriteAllBytesAsync(path, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        var file = new AgentAttachedFile(path, "image/jpeg", "Frame 12.34 s",
            "Rectangle x=100, y=50, width=320, height=180 (scene px)");

        using var attachment = AgentAttachment.CreateFile(file, static _ => { });

        Assert.Multiple(() =>
        {
            Assert.That(attachment.Label, Is.EqualTo("Frame 12.34 s"));
            Assert.That(attachment.Detail, Is.EqualTo("Rectangle x=100, y=50, width=320, height=180 (scene px)"));
            Assert.That(attachment.Snapshot(), Is.EqualTo(new AgentUserAttachment(
                path, "Frame 12.34 s", "image/jpeg",
                "Rectangle x=100, y=50, width=320, height=180 (scene px)", true)));
        });
    }

    // The composer deletes a file it saved once the file leaves it unsent; a sent file stays with its thread (#4930).
    [AvaloniaTest]
    public async Task DeletesAPastedFileRemovedBeforeItIsSentAndKeepsSentAndUserFiles()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        string userFile = Path.Combine(workspace.Root, "notes.txt");
        await File.WriteAllTextAsync(userFile, "Notes");

        await viewModel.PasteTextAsync("Discarded paste");
        string discarded = viewModel.Attachments.Single().Path;
        viewModel.Attachments.Single().Remove();

        await viewModel.PasteTextAsync("Sent paste");
        string sent = viewModel.Attachments.Single().Path;
        viewModel.Prompt = "Read the paste";
        await viewModel.SendAsync();
        // As "Edit" on a sent message does, the sent file and a file of the user's come back and are removed again.
        await viewModel.AddFilesAsync([sent, userFile]);
        foreach (var attachment in viewModel.Attachments.ToArray())
            attachment.Remove();

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(discarded), Is.False);
            Assert.That(File.Exists(sent), Is.True);
            Assert.That(File.Exists(userFile), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task DeletingAThreadDeletesTheFilesOfItsUnsentDraft()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        await viewModel.PasteTextAsync("Sent paste");
        string sent = viewModel.Attachments.Single().Path;
        viewModel.Prompt = "Read the paste";
        await viewModel.SendAsync();
        AgentThreadMetadata thread = viewModel.SelectedThread!;
        await viewModel.PasteTextAsync("Draft paste");
        string draft = viewModel.Attachments.Single().Path;

        await viewModel.DeleteThreadAsync(thread);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(draft), Is.False);
            Assert.That(File.Exists(sent), Is.True, "a sent file is left for the sweep of deleted threads");
        });
    }

    [Test]
    public async Task A_window_opened_during_a_sweep_protects_its_queued_attachments_until_it_closes()
    {
        await using var workspace = new AgentTabTestWorkspace();
        await workspace.ThreadSessions.DisposeAsync();
        string path = Path.Combine(
            Path.GetDirectoryName(HomeLayout.GetPath(workspace.Root, HomeLayout.AgentThreads))!, ".agent-attachments.lock");
        Task<AgentThreadSessionHub> opening;
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            opening = Task.Run(() =>
            {
                started.SetResult();
                return new AgentThreadSessionHub(workspace.Root);
            });
            await started.Task;
            await Task.WhenAny(opening, Task.Delay(100));
        }

        await using var window = await opening.WaitAsync(TestLimits.Hang);
        var queued = await workspace.SavePastedTextAsync("Queued", default);
        AgentAttachmentSweep.Run(path);
        Assert.That(File.Exists(queued.Path), Is.True);
        await window.DisposeAsync();
        Assert.That(File.Exists(queued.Path), Is.False);
    }

    [Test]
    public async Task The_last_window_sweeps_deleted_threads_and_keeps_forks_other_drafts_and_user_files()
    {
        await using var workspace = new AgentTabTestWorkspace();
        await using var other = new AgentThreadSessionHub(workspace.Root);
        string project = workspace.ProjectPath;
        var store = new AgentThreadStore(workspace.Root);
        var thread = await store.CreateAsync(project, "test", "Sent", AgentPermissionMode.Auto);
        var shared = await workspace.SavePastedTextAsync("Shared", default);
        var discarded = await workspace.SavePastedTextAsync("Discarded", default);
        var draft = await workspace.SavePastedTextAsync("Draft", default);
        string user = Path.Combine(Path.GetDirectoryName(shared.Path)!, "my-notes.txt");
        await File.WriteAllTextAsync(user, "Keep");
        async Task Append(AgentAttachedFile file) => await store.AppendAsync(project,
            new AgentUserMessage(thread.Id, Guid.NewGuid(), DateTimeOffset.UtcNow, "Check",
                [new AgentUserAttachment(file.Path, "Paste", "text/plain", "", false)]));
        await Append(shared);
        await store.ForkThreadAsync(project, thread.Id, null, "Fork");
        await Append(discarded);
        await Append(draft);
        await new AgentDraftStore(workspace.Root).SaveByKeyAsync(project + ".other", "draft", new AgentDraft("Draft", [draft]));
        await store.DeleteAsync(project, thread.Id);
        await other.DisposeAsync();
        Assert.That(File.Exists(discarded.Path), Is.True, "Another window may still hold a queued message.");
        await workspace.ThreadSessions.DisposeAsync();
        Assert.That(File.Exists(discarded.Path), Is.False);
        Assert.That(File.Exists(shared.Path), Is.True);
        Assert.That(File.Exists(draft.Path), Is.True);
        Assert.That(File.Exists(user), Is.True);
    }

    [TestCase("drafts.json")]
    [TestCase("broken.jsonl")]
    public async Task A_damaged_record_defers_attachment_cleanup(string fileName)
    {
        await using var workspace = new AgentTabTestWorkspace();
        var file = await workspace.SavePastedTextAsync("Keep", default);
        string project = Path.Combine(HomeLayout.GetPath(workspace.Root, HomeLayout.AgentThreads), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(project);
        await File.WriteAllTextAsync(Path.Combine(project, fileName), "{ not json");

        await workspace.ThreadSessions.DisposeAsync();

        Assert.That(File.Exists(file.Path), Is.True);
    }

    // A draft file that cannot be read keeps its files but not the thread.
    [AvaloniaTest]
    public async Task DeletesAThreadWhoseDraftFileCannotBeRead()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        viewModel.Prompt = "First conversation";
        await viewModel.SendAsync();
        AgentThreadMetadata thread = viewModel.SelectedThread!;
        string timeline = Directory.GetFiles(workspace.Root, $"{thread.Id:N}.jsonl", SearchOption.AllDirectories).Single();
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(timeline)!, "drafts.json"), "{ not json");

        await viewModel.DeleteThreadAsync(thread);

        var threads = await workspace.Runtime.ListThreadsAsync(workspace.ProjectPath);
        Assert.That(threads.Select(item => item.Id), Does.Not.Contain(thread.Id));
    }

    // A file the composer lets go of while its message waits to be sent stays for that message.
    [AvaloniaTest]
    public async Task KeepsAFileRemovedWhileItsMessageWaitsToBeSent()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        await viewModel.PasteTextAsync("Pasted notes");
        string pasted = viewModel.Attachments.Single().Path;
        viewModel.Prompt = "Read the notes";
        bool removed = false;
        viewModel.PropertyChanged += (_, args) =>
        {
            // The message waits for its thread from here. The disk can be quick enough for the send to go through at once.
            if (args.PropertyName == nameof(viewModel.CanManage) && !viewModel.CanManage && !removed)
            {
                removed = true;
                viewModel.Attachments.Single().Remove();
            }
        };

        await viewModel.SendAsync();

        Assert.That(removed, Is.True);
        Assert.That(File.Exists(pasted), Is.True);
    }

    // A file another composer's draft still lists stays when one composer lets go of it.
    [AvaloniaTest]
    public async Task KeepsAnUnsentFileThatAnotherDraftStillLists()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var first = workspace.CreateWorkspace(workspace.Editor);
        using var second = workspace.CreateWorkspace(workspace.Editor);
        await first.InitializeAsync();
        await second.InitializeAsync();
        await first.PasteTextAsync("Shared notes");
        string pasted = first.Attachments.Single().Path;
        await second.AddFilesAsync([pasted]);

        first.Attachments.Single().Remove();

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(pasted), Is.True);
            Assert.That(second.Attachments.Select(item => item.Path), Does.Contain(pasted));
        });
    }
}

internal sealed class AgentTabTestWorkspace : IAgentWorkspaceHost, IAsyncDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("beutl-agent-tab-");
    private readonly AgentAttachmentStore _attachmentStore;
    private Guid? _revertibleTurn;

    public AgentTabTestWorkspace(IAgentNotificationSoundPlayer? soundPlayer = null, bool probeVersions = false)
    {
        _attachmentStore = new(Root);
        Runtime = new AgentRuntimeManager(Bridge, new AgentThreadStore(Root), new AgentBinaryLocator(probeVersions));
        ThreadSessions = new(Root, soundPlayer);
    }

    public AgentRuntimeManager Runtime { get; }
    public AgentThreadSessionHub ThreadSessions { get; }
    public AgentTabTestBridge Bridge { get; } = new();
    public IEditorContext Editor { get; init; } = Mock.Of<IEditorContext>();
    public string Root => _directory.FullName;
    public string ProjectPath => Path.Combine(Root, "test.beutl");
    public IProperty<bool> FollowLiveMcpEdits { get; } = Property.CreateValue(false);
    public string DefaultProviderId { get; init; } = "";
    public AgentPermissionMode DefaultPermissionMode { get; init; } = AgentPermissionMode.Auto;
    public string? DefaultModel { get; init; }
    public string? DefaultReasoningEffort { get; init; }
    public bool SuggestNextMessage
    {
        get;
        set
        {
            field = value;
            RuntimeSettingsChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SuggestNextMessage)));
        }
    }
    public bool EnableNotifications { get; set; } = true;
    public bool EnableNotificationSound { get; set; } = true;
    // Those of the main window, for a turn whose editor shows none.
    public INotificationService? WindowNotifications { get; init; }
    public Window? SettingsOwner { get; private set; }
    public bool SteerOnSend
    {
        get;
        set
        {
            field = value;
            RuntimeSettingsChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SteerOnSend)));
        }
    }
    public event EventHandler<PropertyChangedEventArgs>? RuntimeSettingsChanged;
    public AgentComposerSendKey ComposerSendKey
    {
        get;
        set
        {
            field = value;
            RuntimeSettingsChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ComposerSendKey)));
        }
    }
    public int TransactionCount { get; init; }
    public IReadOnlyList<string>? TransactionChanges { get; init; }
    public IReadOnlyList<AgentTurnSceneEdits>? SceneEdits { get; init; }
    public AgentTurnRevertResult RevertResult { get; set; } = AgentTurnRevertResult.Reverted;
    public IReadOnlyList<string> UnrevertedScenes { get; set; } = [];
    public bool IncludedScene { get; private set; }
    public IReadOnlyList<AgentAttachedFile> SentAttachments { get; private set; } = [];
    public List<(string Prompt, IEditorContext? Editor, bool IncludeScene, IReadOnlyList<AgentAttachedFile> Attachments)> Submissions { get; } = [];

    public ReactivePropertySlim<ImmutableArray<IRunningOutput>> RunningOutputs { get; } = new([]);
    IReadOnlyReactiveProperty<ImmutableArray<IRunningOutput>> IAgentWorkspaceHost.RunningOutputs => RunningOutputs;

    public IReadOnlyList<AgentProviderDescriptor> ProviderDescriptors { get; init; } =
        [AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! }];

    public IReadOnlyList<AgentProviderDescriptor> GetProviders() => ProviderDescriptors;
    public IReadOnlyList<AgentComposerSuggestion> BundledSkills { get; init; } = [];

    public AgentTabViewModel CreateWorkspace(IEditorContext editor) => new(this, editor, ProjectPath);

    public Task OpenAiAgentSettingsAsync(Window owner)
    {
        SettingsOwner = owner;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AgentMentionCandidate>> GetMentionCandidatesAsync(
        IEditorContext editor, string projectPath, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AgentMentionCandidate>>([]);

    public async Task<AgentTurnSummary> RunTurnAsync(
        IEditorContext? editor, string projectPath, AgentProviderDescriptor provider, AgentTurnRequest request,
        AgentTurnCallbacks callbacks, CancellationToken cancellationToken)
    {
        await Runtime.PrepareAsync(isAskedFor: true, cancellationToken);
        IncludedScene = request.IncludeSceneContext ?? true;
        SentAttachments = AttachedFiles(request);
        Submissions.Add((request.Text, editor, IncludedScene, SentAttachments));
        var result = await Runtime.RunTurnAsync(projectPath, provider, request,
            [new StdioMcpServerSpec("beutl", "test")], callbacks, cancellationToken);
        if (TransactionCount > 0)
        {
            _revertibleTurn = result.TurnId;
            var entry = new AgentTurnHistoryRecorded(request.ThreadId, result.TurnId, DateTimeOffset.UtcNow, TransactionCount,
                TransactionChanges, SceneEdits);
            await Runtime.RecordTurnHistoryAsync(projectPath, entry);
            callbacks.Timeline(entry);
        }
        return result;
    }

    public Task<bool> SteerTurnAsync(IEditorContext? editor, string projectPath, AgentTurnRequest request,
        CancellationToken cancellationToken)
    {
        Submissions.Add((request.Text, editor, request.IncludeSceneContext ?? true, AttachedFiles(request)));
        return Runtime.SteerTurnAsync(request, cancellationToken);
    }

    public Task<AgentThreadMetadata> CompactContextAsync(
        string projectPath, Guid threadId, AgentProviderDescriptor provider, AgentTurnCallbacks callbacks, CancellationToken cancellationToken)
        => Runtime.CompactContextAsync(projectPath, threadId, provider, [], callbacks, cancellationToken);

    private static IReadOnlyList<AgentAttachedFile> AttachedFiles(AgentTurnRequest request)
        => request.Attachments?.Select(attachment => new AgentAttachedFile(
            attachment.Path, attachment.MediaType, attachment.Label, attachment.Detail)).ToArray() ?? [];

    public Task<AgentAttachedFile> CaptureFrameAsync(IEditorContext editor, CancellationToken cancellationToken) =>
        Task.FromResult(new AgentAttachedFile(Path.Combine(Root, "frame.png"), "image/png"));

    public Func<AgentMarkdownLink, CancellationToken, Task<bool>>? OpenMarkdownLink { get; set; }

    public Task<bool> TryOpenMarkdownLinkAsync(IEditorContext editor, string projectPath, AgentMarkdownLink link,
        CancellationToken cancellationToken) => OpenMarkdownLink?.Invoke(link, cancellationToken) ?? Task.FromResult(false);

    public AgentLiveObject? FindLiveObject(IEditorContext editor, Guid objectId, Guid? elementId, Guid? sceneId) => null;

    public Task<AgentAttachedFile> SavePastedImageAsync(Avalonia.Media.Imaging.Bitmap image, CancellationToken cancellationToken) =>
        _attachmentStore.SavePastedImageAsync(image, cancellationToken);

    public Task<AgentAttachedFile> SavePastedTextAsync(string text, CancellationToken cancellationToken) =>
        _attachmentStore.SavePastedTextAsync(text, cancellationToken);

    public Task<AgentAttachedFile> SaveFrameImageAsync(byte[] image, CancellationToken cancellationToken) =>
        _attachmentStore.SaveAsync("frame-", ".jpg", "image/jpeg", stream => stream.Write(image), cancellationToken);

    public Task<AgentMarkedElements> FindMarkedElementsAsync(
        IEditorContext editor, MediaTime time, AgentNoteRegion region, CancellationToken cancellationToken)
        => Task.FromResult(new AgentMarkedElements(region, []));

    public Task<AgentAttachedFile> CaptureMarkedFrameAsync(IEditorContext editor, AgentNoteRegion region, CancellationToken cancellationToken)
        => SaveFrameImageAsync([], cancellationToken);

    public void MarkAttachmentsSent(IEnumerable<string> paths) => _attachmentStore.MarkSent(paths);

    public void DeleteUnsentAttachment(string path) => _attachmentStore.DeleteUnsent(path);

    public bool CanRevertTurn(IEditorContext editor, Guid turnId) => _revertibleTurn == turnId;

    // Stands in for what the scenes hold of the turns' edits.
    public Func<IReadOnlyList<AgentTurnHistoryRecorded>, AgentTurnEdits?>? TurnEdits { get; set; }
    public List<Guid[]> RevertedTurns { get; } = [];
    public List<Guid> ForgottenTurns { get; } = [];

    public AgentTurnEdits? FindTurnEdits(IEditorContext editor, IReadOnlyList<AgentTurnHistoryRecorded> turns) => TurnEdits?.Invoke(turns);

    public Task<AgentTurnRevert> RevertTurnsAsync(IEditorContext editor, IReadOnlySet<Guid> turnIds, CancellationToken cancellationToken)
    {
        RevertedTurns.Add([.. turnIds]);
        return Task.FromResult(new AgentTurnRevert(RevertResult, UnrevertedScenes));
    }

    public void ForgetTurn(Guid turnId) => ForgottenTurns.Add(turnId);

    // Stands in for the scenes that are kept of the turns.
    public Beutl.Media.PixelSize? TurnFrameSize { get; set; }
    public Func<Guid, Task<AgentTurnFrames?>>? RenderTurn { get; set; }

    public Beutl.Media.PixelSize? FindTurnFrameSize(Guid turnId) => TurnFrameSize;

    public Task<AgentTurnFrames?> RenderTurnAsync(IEditorContext editor, Guid turnId, CancellationToken cancellationToken)
        => RenderTurn?.Invoke(turnId) ?? Task.FromResult<AgentTurnFrames?>(null);

    public event EventHandler? TurnHistoryChanged;

    // Stands in for an edit or undo in a scene a turn edited, after which only revertibleTurn can be reverted.
    public void ChangeTurnHistory(Guid? revertibleTurn)
    {
        _revertibleTurn = revertibleTurn;
        TurnHistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<AgentTurnRevert> RevertTurnAsync(IEditorContext editor, Guid turnId, CancellationToken cancellationToken)
    {
        if (RevertResult == AgentTurnRevertResult.Reverted)
            _revertibleTurn = null;
        return Task.FromResult(new AgentTurnRevert(RevertResult, UnrevertedScenes));
    }

    public async ValueTask DisposeAsync()
    {
        await ThreadSessions.DisposeAsync();
        await Runtime.DisposeAsync();
        _directory.Delete(recursive: true);
    }
}

internal sealed class AgentTabTestBridge : IAgentRuntimeBridge
{
    public event Action<AgentTimelineEvent>? TimelineEventReceived;
    public Func<AgentPermissionRequest, CancellationToken, Task<AgentPermissionDecision>>? PermissionHandler { get; set; }
    public Func<AgentUserQuestionRequest, CancellationToken, Task<IReadOnlyDictionary<string, string[]>>>? QuestionHandler { get; set; }
    public event Action? NodeStatusChanged;
    public bool HasNode { get; set; } = true;
    public RuntimeComponentStatus NodeStatus { get; private set; } = RuntimeComponentStatus.Idle;
    // The download of Node.js, which whoever needs it waits for, and how often it was asked for.
    public Task NodeDownload { get; set; } = Task.CompletedTask;
    public int NodeRequests;
    public Func<AgentTurnRequest, CancellationToken, Task>? Script { get; set; }
    public bool SupportsSteer { get; set; } = true;
    public Func<Guid, Guid, string, AgentBackgroundStopResult>? StopTask { get; set; }
    public Func<Guid, Guid, CancellationToken, Task<AgentCompactionResult>>? Compact { get; set; }
    public AgentSessionOpenRequest? OpenedSession { get; private set; }
    // What a session waits for to be open. A provider takes a while.
    public Task SessionOpening { get; set; } = Task.CompletedTask;
    // What a provider waits for before it reports its models. Its CLI takes seconds to start.
    public Task ModelListing { get; set; } = Task.CompletedTask;
    public Func<AgentModelListRequest, IReadOnlyList<AgentModelDescriptor>>? ModelCatalog { get; set; }
    // What the provider says of its plan, and how often it was asked.
    public IReadOnlyList<AgentUsageLimit> PlanLimits { get; set; } = [];
    public int PlanRequests;
    // Lets a turn fail once its script has run.
    public Func<AgentTurnRequest, AgentTurnFailed?>? Failure { get; set; }
    public Func<AgentComposerSuggestionRequest, IReadOnlyList<AgentComposerSuggestion>>? SuggestionCatalog { get; set; }
    // What a model says to a question that belongs to no thread.
    public Func<AgentTextRequest, Task<string>>? Answer { get; set; }

    public void Emit(AgentTimelineEvent entry) => TimelineEventReceived?.Invoke(entry);

    public void ReportNode(RuntimeComponentStatus status)
    {
        NodeStatus = status;
        NodeStatusChanged?.Invoke();
    }

    public Task PrepareAsync(bool isAskedFor, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref NodeRequests);
        return NodeDownload.WaitAsync(cancellationToken);
    }

    public async Task<AgentTurnSummary> RunTurnAsync(AgentTurnRequest request, CancellationToken cancellationToken = default)
    {
        var (thread, turn, text, _) = request;
        Emit(new AgentTurnStarted(thread, turn, DateTimeOffset.UtcNow) { IsContinuation = request.IsContinuation });
        if (!request.IsContinuation)
            Emit(new AgentUserMessage(thread, turn, DateTimeOffset.UtcNow, text, request.Attachments, request.IncludeSceneContext, request.Mentions, request.Notes));
        if (Script is { } script)
            await script(request, cancellationToken);
        if (Failure?.Invoke(request) is { } failed)
        {
            Emit(failed);
            return new AgentTurnSummary(turn, AgentTurnStatus.Failed, failed.Error);
        }
        Emit(new AgentTurnCompleted(thread, turn, DateTimeOffset.UtcNow));
        return new AgentTurnSummary(turn, AgentTurnStatus.Completed);
    }

    public async Task<AgentPermissionDecision> AskPermissionAsync(AgentTurnRequest turn, string tool, string? server,
        CancellationToken ct, string? description = null, IReadOnlyList<AgentPermissionOption>? options = null)
    {
        var request = new AgentPermissionRequest(Guid.NewGuid().ToString(), turn.ThreadId, turn.TurnId, tool, server,
            Description: description, Options: options);
        Emit(new AgentPermissionRequested(turn.ThreadId, turn.TurnId, DateTimeOffset.UtcNow, request));
        var decision = await PermissionHandler!(request, ct);
        Emit(new AgentPermissionResolved(turn.ThreadId, turn.TurnId, DateTimeOffset.UtcNow, request.RequestId, decision));
        return decision;
    }

    public async Task<IReadOnlyDictionary<string, string[]>> AskQuestionAsync(AgentTurnRequest turn, IReadOnlyList<AgentQuestion> questions, CancellationToken ct)
    {
        var request = new AgentUserQuestionRequest(Guid.NewGuid().ToString(), turn.ThreadId, turn.TurnId, questions);
        Emit(new AgentUserQuestionRequested(turn.ThreadId, turn.TurnId, DateTimeOffset.UtcNow, request));
        bool answered = false;
        try
        {
            var answers = await QuestionHandler!(request, ct);
            answered = answers.Count > 0;
            return answers;
        }
        finally
        {
            Emit(new AgentUserQuestionResolved(turn.ThreadId, turn.TurnId, DateTimeOffset.UtcNow, request.RequestId, answered));
        }
    }

    public async Task<IReadOnlyList<AgentModelDescriptor>> ListModelsAsync(AgentModelListRequest request, CancellationToken cancellationToken = default)
    {
        await ModelListing.WaitAsync(cancellationToken);
        return ModelCatalog?.Invoke(request) ?? [];
    }
    public Task<IReadOnlyList<AgentComposerSuggestion>> ListComposerSuggestionsAsync(
        AgentComposerSuggestionRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(SuggestionCatalog?.Invoke(request) ?? []);
    public Task<IReadOnlyList<AgentUsageLimit>> ReadUsageLimitsAsync(AgentUsageLimitRequest request, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref PlanRequests);
        return Task.FromResult(PlanLimits);
    }
    public Task<string> GenerateTextAsync(AgentTextRequest request, CancellationToken cancellationToken = default)
        => Answer?.Invoke(request).WaitAsync(cancellationToken) ?? Task.FromResult("");
    public async Task<AgentSessionInfo> OpenSessionAsync(AgentSessionOpenRequest request, CancellationToken cancellationToken = default)
    {
        OpenedSession = request;
        await SessionOpening.WaitAsync(cancellationToken);
        return new AgentSessionInfo(request.ExternalSessionId);
    }
    public Task<bool> SteerTurnAsync(AgentTurnRequest request, CancellationToken cancellationToken = default)
    {
        if (SupportsSteer)
            Emit(new AgentUserMessage(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, request.Text,
                request.Attachments, request.IncludeSceneContext, request.Mentions, request.Notes));
        return Task.FromResult(SupportsSteer);
    }
    public Task<AgentBackgroundStopResult> StopBackgroundTaskAsync(
        Guid threadId, Guid turnId, string toolCallId, CancellationToken cancellationToken = default)
        => Task.FromResult(StopTask?.Invoke(threadId, turnId, toolCallId) ?? AgentBackgroundStopResult.Unsupported);
    public Task<AgentCompactionResult> CompactContextAsync(Guid threadId, Guid turnId, CancellationToken cancellationToken = default)
        => Compact?.Invoke(threadId, turnId, cancellationToken) ?? Task.FromResult(new AgentCompactionResult(AgentCompactionStatus.Unsupported));
    public Task CancelTurnAsync(Guid threadId, Guid turnId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task SetPermissionModeAsync(Guid threadId, AgentPermissionMode mode, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task SetModelAsync(Guid threadId, string? model, string? reasoningEffort, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public List<Guid> ClosedSessions { get; } = [];
    // What the worker still sends while it closes a session.
    public Action? Closing { get; set; }
    public Task CloseSessionAsync(Guid threadId, CancellationToken cancellationToken = default)
    {
        lock (ClosedSessions)
            ClosedSessions.Add(threadId);
        Closing?.Invoke();
        return Task.CompletedTask;
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
