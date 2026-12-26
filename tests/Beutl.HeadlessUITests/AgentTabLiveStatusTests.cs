using System.Globalization;
using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Language;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The status at the end of a turn says what the agent does, unless a row in sight says it already: the thought the agent has,
// or the tool it runs. Then the status leaves the timeline until no row in sight says it.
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
            await UntilGoneAsync(model);
            var thought = model.Timeline.OfType<AgentReasoningItem>().Single();
            Assert.That(thought.IsFinished, Is.False);
            Assert.That(thought.Title, Does.StartWith(AgentStrings.ThinkingInProgress));

            workspace.Bridge.Emit(
                new AgentToolCallStarted(thread, turn, DateTimeOffset.UtcNow, "scene", "get_scene", "beutl")
            );
            await HeadlessTestHelpers.WaitUntilAsync(() => thought.IsFinished);
            Assert.That(Status(model), Is.Null, "The status showed below the tool that runs right above it.");
            Assert.That(thought.Title, Is.EqualTo(thought.Summary));
            // The row says it in the status's words, and shows the tool's name with its server once it is done.
            var tool = Tool(model, "scene");
            Assert.That(
                (tool.Heading, tool.ShowsServerName),
                Is.EqualTo((string.Format(CultureInfo.CurrentCulture, AgentStrings.RunningTool, "get_scene"), false))
            );

            workspace.Bridge.Emit(
                new AgentToolCallCompleted(thread, turn, DateTimeOffset.UtcNow, "scene", AgentToolStatus.Completed)
            );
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

    // As Codex tells its thoughts: a bold heading for each, and seldom more.
    [AvaloniaTest]
    public async Task A_thought_says_what_it_is_about_as_soon_as_a_heading_is_complete()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (thread, turn, run) = await StartTurnAsync(workspace, model, end.Task);
        try
        {
            void Think(string text, string? agent = null) =>
                workspace.Bridge.Emit(new AgentReasoningDelta(thread, turn, DateTimeOffset.UtcNow, text, agent));
            Think("**Looking at the scene**\n\n**Choosing");
            await HeadlessTestHelpers.WaitUntilAsync(() => model.Timeline.OfType<AgentReasoningItem>().Any());
            var thought = model.Timeline.OfType<AgentReasoningItem>().Single();
            Assert.That(thought.Title, Does.StartWith("Looking at the scene… "));
            Think(" fonts**\nThe title needs a **serif** one.\n\n");
            await HeadlessTestHelpers.WaitUntilAsync(() => thought.Heading == "Choosing fonts");
            Assert.That(thought.Title, Does.StartWith("Choosing fonts… "));
            Assert.That(
                thought.PlainText,
                Is.EqualTo("Looking at the scene\n\nChoosing fonts\nThe title needs a **serif** one.")
            );

            workspace.Bridge.Emit(
                new AgentToolCallStarted(thread, turn, DateTimeOffset.UtcNow, "worker", "spawnAgent", Subagent: new())
            );
            await HeadlessTestHelpers.WaitUntilAsync(() => model.Timeline.OfType<AgentToolItem>().Any());
            Think("**Checking the", "worker");
            Think(" opening frame**", "worker");
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                Tool(model, "worker").WorkPreview == "Checking the opening frame"
            );
            Assert.That(thought.Title, Is.EqualTo(thought.Summary));

            Think("**It** is **not** a heading.\n**Nor** is **this**");
            await HeadlessTestHelpers.WaitUntilAsync(() => model.Timeline.OfType<AgentReasoningItem>().Count() == 2);
            var prose = model.Timeline.OfType<AgentReasoningItem>().Last();
            Assert.That(
                (prose.Heading, prose.PlainText),
                Is.EqualTo(((string?)null, "**It** is **not** a heading.\n**Nor** is **this**"))
            );
            Assert.That(prose.Title, Does.StartWith(AgentStrings.ThinkingInProgress));
        }
        finally
        {
            end.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    // A tool that ended below one that still runs does not bring the status back for the one above.
    [AvaloniaTest]
    public async Task A_tool_that_still_runs_above_one_that_ended_keeps_the_status_away()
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
            await UntilGoneAsync(model);

            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "grep", AgentToolStatus.Completed));
            await HeadlessTestHelpers.WaitUntilAsync(() => Tool(model, "grep").IsSuccessful);
            Assert.That(Tool(model, "read").IsInProgress, Is.True);
            Assert.That(Status(model), Is.Null, "The status came back for the tool that still runs above.");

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
            await UntilGoneAsync(model);

            model.Prompt = "Keep the music.";
            await model.SendAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                model.DisplayTimeline.OfType<AgentTurnWorkItem>().Count() == 2
            );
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
    // follows whole entries, so it comes back saying that the agent thinks, and never what the tool did a step before.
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
            await UntilThinkingAsync(model);
            var item = model.DisplayTimeline.OfType<AgentLiveStatusItem>().Single();
            var now = DateTimeOffset.UtcNow;
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "first", "Read"));
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "first", AgentToolStatus.Completed));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "second", "Read"));
            await HeadlessTestHelpers.WaitUntilAsync(() => model.Timeline.OfType<AgentToolItem>().Count() == 2);
            await UntilGoneAsync(model);

            List<string> said = [];
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AgentLiveStatusItem.Status) && item.Status is { } status)
                    said.Add(status.Text);
            };
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "second", AgentToolStatus.Completed));
            await HeadlessTestHelpers.WaitUntilAsync(() => model.Timeline.OfType<AgentToolGroupItem>().Any());
            await UntilThinkingAsync(model);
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
        AgentTabTestWorkspace workspace,
        AgentTabViewModel model,
        Task end
    )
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
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            model.DisplayTimeline.OfType<AgentTurnWorkItem>().Any(section => section.Header.IsRunning)
        );
        return (request.ThreadId, request.TurnId, run);
    }

    // What the status at the end of the timeline says, or null when it is not there.
    private static AgentLiveStatus? Status(AgentTabViewModel model) =>
        model.DisplayTimeline.LastOrDefault() is AgentLiveStatusItem { Status: { } status } ? status : null;

    private static AgentToolItem Tool(AgentTabViewModel model, string id) =>
        model.Timeline.OfType<AgentToolItem>().Single(tool => tool.ToolCallId == id);

    private static async Task UntilGoneAsync(AgentTabViewModel model)
    {
        try
        {
            await HeadlessTestHelpers.WaitUntilAsync(() => !model.DisplayTimeline.OfType<AgentLiveStatusItem>().Any());
        }
        catch (TimeoutException)
        {
            Assert.Fail($"The status still said \"{Status(model)?.Text}\" below a row that says it.");
        }
    }

    // With or without the time that has gone by since the agent began to think.
    private static Task UntilThinkingAsync(AgentTabViewModel model) =>
        UntilSaysAsync(
            model,
            text => text.StartsWith(AgentStrings.ThinkingInProgress, StringComparison.Ordinal),
            "that the agent thinks"
        );

    private static Task UntilSaysAsync(AgentTabViewModel model, string text) =>
        UntilSaysAsync(model, said => said == text, $"\"{text}\"");

    private static async Task UntilSaysAsync(AgentTabViewModel model, Func<string, bool> says, string expected)
    {
        try
        {
            await HeadlessTestHelpers.WaitUntilAsync(() => Status(model) is { } status && says(status.Text));
        }
        catch (TimeoutException)
        {
            string said = Status(model) is { } status ? $"said \"{status.Text}\"" : "was not there";
            Assert.Fail($"The status {said} instead of saying {expected}.");
        }
    }
}
