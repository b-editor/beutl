using System.Globalization;
using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Language;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The status at the end of a turn says what the agent does, unless a row in sight says it already: the thought the agent has,
// or the tool it runs. Then the status keeps its place and says nothing.
[TestFixture]
public sealed class AgentTabLiveStatusTests
{
    [AvaloniaTest]
    public async Task A_thought_and_a_tool_say_in_their_rows_what_the_agent_does_and_the_status_says_the_rest()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (thread, turn, run) = await StartTurnAsync(workspace, model, end.Task);
        try
        {
            await UntilThinkingAsync(model);

            workspace.Bridge.Emit(new AgentReasoningDelta(thread, turn, DateTimeOffset.UtcNow, "Check the title."));
            await UntilSilentAsync(model);
            var thought = model.Timeline.OfType<AgentReasoningItem>().Single();
            Assert.That(thought.IsFinished, Is.False);
            Assert.That(thought.Title, Does.StartWith(AgentStrings.ThinkingInProgress));

            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, DateTimeOffset.UtcNow, "scene", "get_scene", "beutl"));
            await HeadlessTestHelpers.WaitUntilAsync(() => thought.IsFinished);
            Assert.That(Status(model)?.IsSaid, Is.False, "The status spoke of the tool that runs right above it.");
            Assert.That(thought.Title, Is.EqualTo(thought.Summary));
            // The row says it in the status's words, and shows the tool's name with its server once it is done.
            var tool = Tool(model, "scene");
            Assert.That((tool.Heading, tool.ShowsServerName),
                Is.EqualTo((string.Format(CultureInfo.CurrentCulture, AgentStrings.RunningTool, "get_scene"), false)));

            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, DateTimeOffset.UtcNow, "scene", AgentToolStatus.Completed));
            await UntilThinkingAsync(model);
            Assert.That((tool.Heading, tool.ShowsServerName), Is.EqualTo(("get_scene", true)));

            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, DateTimeOffset.UtcNow, "The cut", "reply"));
            await UntilSaysAsync(model, AgentStrings.Working);
        }
        finally
        {
            end.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    // A tool that ended below one that still runs does not make the status speak of the one above.
    [AvaloniaTest]
    public async Task A_tool_that_still_runs_above_one_that_ended_keeps_the_status_silent()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (thread, turn, run) = await StartTurnAsync(workspace, model, end.Task);
        try
        {
            var now = DateTimeOffset.UtcNow;
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "read", "Read"));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "grep", "Grep"));
            await HeadlessTestHelpers.WaitUntilAsync(() => model.Timeline.OfType<AgentToolItem>().Count() == 2);
            await UntilSilentAsync(model);

            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "grep", AgentToolStatus.Completed));
            await HeadlessTestHelpers.WaitUntilAsync(() => Tool(model, "grep").IsSuccessful);
            Assert.That(Tool(model, "read").IsInProgress, Is.True);
            Assert.That(Status(model)?.IsSaid, Is.False, "The status spoke of the tool that still runs above.");

            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "read", AgentToolStatus.Completed));
            await UntilThinkingAsync(model);
        }
        finally
        {
            end.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    // A steer folds the part of the turn before it away, with the tool that runs there, so the status says it again.
    [AvaloniaTest]
    public async Task The_status_speaks_of_a_tool_that_a_steer_folded_away()
    {
        await using var workspace = new AgentTabTestWorkspace { SteerOnSend = true };
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (thread, turn, run) = await StartTurnAsync(workspace, model, end.Task);
        try
        {
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, DateTimeOffset.UtcNow, "cmd", "Bash"));
            await HeadlessTestHelpers.WaitUntilAsync(() => model.Timeline.OfType<AgentToolItem>().Any());
            await UntilSilentAsync(model);

            model.Prompt = "Keep the music.";
            await model.SendAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() => model.DisplayTimeline.OfType<AgentTurnWorkItem>().Count() == 2);
            var before = model.DisplayTimeline.OfType<AgentTurnWorkItem>().First();
            Assert.That((before.Header.IsRunning, before.IsExpanded), Is.EqualTo((false, false)));
            Assert.That(before.Entries.OfType<AgentToolItem>().Single().IsInProgress, Is.True);
            await UntilSaysAsync(model, string.Format(CultureInfo.CurrentCulture, AgentStrings.RunningTool, "Bash"));
        }
        finally
        {
            end.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    // A tool that ends folds into a group with the one before it, in the same entry that has the agent think again. The status
    // follows whole entries, so it never speaks of the tool in between.
    [AvaloniaTest]
    public async Task The_status_never_says_what_an_entry_leaves_half_done()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (thread, turn, run) = await StartTurnAsync(workspace, model, end.Task);
        try
        {
            var now = DateTimeOffset.UtcNow;
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "first", "Read"));
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "first", AgentToolStatus.Completed));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "second", "Read"));
            await HeadlessTestHelpers.WaitUntilAsync(() => model.Timeline.OfType<AgentToolItem>().Count() == 2);
            await UntilSilentAsync(model);

            var item = (AgentLiveStatusItem)model.DisplayTimeline.Last();
            List<string?> said = [];
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AgentLiveStatusItem.Status))
                    said.Add(item.Status is { IsSaid: true } status ? status.Text : null);
            };
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "second", AgentToolStatus.Completed));
            await HeadlessTestHelpers.WaitUntilAsync(() => model.Timeline.OfType<AgentToolGroupItem>().Any());
            Assert.That(said, Has.Count.EqualTo(1), $"The status said {string.Join(", ", said)}.");
            Assert.That(said[0], Does.StartWith(AgentStrings.ThinkingInProgress));
        }
        finally
        {
            end.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    // Sends a message, and returns once the agent has its turn, which lasts until end is done.
    private static async Task<(Guid Thread, Guid Turn, Task Run)> StartTurnAsync(
        AgentTabTestWorkspace workspace, AgentTabViewModel model, Task end)
    {
        var started = new TaskCompletionSource<AgentTurnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = (request, ct) =>
        {
            started.TrySetResult(request);
            return end.WaitAsync(ct);
        };
        model.Prompt = "Check the cut.";
        Task run = model.SendAsync();
        AgentTurnRequest request = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await HeadlessTestHelpers.WaitUntilAsync(() => model.DisplayTimeline.OfType<AgentTurnWorkItem>().Any(section => section.Header.IsRunning));
        return (request.ThreadId, request.TurnId, run);
    }

    private static AgentLiveStatus? Status(AgentTabViewModel model)
        => model.DisplayTimeline.LastOrDefault() is AgentLiveStatusItem { Status: { } status } ? status : null;

    private static AgentToolItem Tool(AgentTabViewModel model, string id)
        => model.Timeline.OfType<AgentToolItem>().Single(tool => tool.ToolCallId == id);

    private static Task UntilSilentAsync(AgentTabViewModel model)
        => UntilAsync(model, status => !status.IsSaid, "nothing, below a row that says it");

    // With or without the time that has gone by since the agent began to think.
    private static Task UntilThinkingAsync(AgentTabViewModel model)
        => UntilAsync(model, status => status.IsSaid && status.Text.StartsWith(AgentStrings.ThinkingInProgress, StringComparison.Ordinal),
            "that the agent thinks");

    private static Task UntilSaysAsync(AgentTabViewModel model, string text)
        => UntilAsync(model, status => status.IsSaid && status.Text == text, $"\"{text}\"");

    private static async Task UntilAsync(AgentTabViewModel model, Func<AgentLiveStatus, bool> condition, string expected)
    {
        try
        {
            await HeadlessTestHelpers.WaitUntilAsync(() => Status(model) is { } status && condition(status));
        }
        catch (TimeoutException)
        {
            string said = Status(model) is { IsSaid: true } status ? $"\"{status.Text}\"" : "nothing";
            Assert.Fail($"The status said {said} instead of {expected}.");
        }
    }
}
