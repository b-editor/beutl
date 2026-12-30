using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Testing.Headless;
using Moq;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

// Acting on agent threads from the phone (#5540): new threads, messages, answers and stops, through the same thread
// sessions as the desktop's Agent tab.
[TestFixture]
[NonParallelizable] // uses the shared test app configuration
public sealed class RemoteThreadActionTests
{
    private static readonly TimeSpan s_timeout = RemoteTestPhone.Timeout;

    [AvaloniaTest]
    public async Task A_phone_creates_a_thread_sends_messages_and_stops_the_turn()
    {
        await using var harness = await Harness.StartAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Workspace.Bridge.Script = async (_, cancellationToken) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };

        var providers = await harness.RequestAsync<RemoteAgentProviders>(RemoteThreadWriteMethods.Providers, null);
        RemoteAgentProvider codex = providers.Providers.Single();
        Assert.Multiple(() =>
        {
            Assert.That(codex.Id, Is.EqualTo("codex"));
            Assert.That(codex.IsAvailable, Is.True);
            Assert.That(codex.Models, Is.Not.Empty, "the built-in models before the provider reported any");
            Assert.That(providers.DefaultPermissionMode, Is.EqualTo(RemotePermissionMode.Supervised));
        });

        var created = await harness.RequestAsync<RemoteThreadCreated>(RemoteThreadWriteMethods.Create,
            new RemoteThreadCreateParams(harness.ProjectId, codex.Id, PermissionMode: RemotePermissionMode.FullAccess));
        Guid threadId = Guid.Parse(created.ThreadId);
        AgentThreadMetadata thread = (await harness.Workspace.Runtime.ListThreadsAsync(harness.ProjectFile)).Single();
        Assert.Multiple(() =>
        {
            Assert.That(thread.Id, Is.EqualTo(threadId));
            Assert.That(thread.PermissionMode, Is.EqualTo(AgentPermissionMode.FullAccess));
            Assert.That(thread.HasPlaceholderTitle, Is.True);
        });

        var reference = new RemoteThreadParams(harness.ProjectId, created.ThreadId);
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        var sent = await harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Make the title bigger"));
        Assert.That(sent.IsQueued, Is.False);
        Assert.That(sent.TurnId, Is.Not.Null);
        await started.Task.WaitAsync(s_timeout);
        var message = await harness.NextEventAsync("userMessage");
        Assert.Multiple(() =>
        {
            Assert.That(message.GetProperty("turnId").GetString(), Is.EqualTo(sent.TurnId));
            Assert.That(message.GetProperty("text").GetString(), Is.EqualTo("Make the title bigger"));
            Assert.That(harness.Workspace.Submissions.Single().Editor, Is.Null, "no editor of the project is open");
        });
        thread = (await harness.Workspace.Runtime.ListThreadsAsync(harness.ProjectFile)).Single();
        Assert.That((thread.HasPlaceholderTitle, thread.HasAutomaticTitle), Is.EqualTo((false, true)), "the first message names the thread");

        var queued = await harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Then make it red"));
        Assert.That(queued, Is.EqualTo(new RemoteThreadSent(null, IsQueued: true)), "queued behind the running turn, as the tab does");

        await harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.CancelTurn, reference);
        var cancelled = await harness.NextEventAsync("turnCancelled");
        Assert.That(cancelled.GetProperty("turnId").GetString(), Is.EqualTo(sent.TurnId));
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Workspace.Runtime.GetActiveThreads().Count == 0);
        Assert.That(harness.Workspace.Submissions, Has.Count.EqualTo(1), "a stopped turn leaves the queue waiting, as in the tab");
    }

    [AvaloniaTest]
    public async Task A_phone_message_carries_a_preview_frame_and_rectangle()
    {
        await using var harness = await Harness.StartAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Workspace.Bridge.Script = async (_, cancellationToken) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };

        var providers = await harness.RequestAsync<RemoteAgentProviders>(RemoteThreadWriteMethods.Providers, null);
        var created = await harness.RequestAsync<RemoteThreadCreated>(RemoteThreadWriteMethods.Create,
            new RemoteThreadCreateParams(harness.ProjectId, providers.Providers.Single().Id));
        Guid threadId = Guid.Parse(created.ThreadId);
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe,
            new RemoteThreadParams(harness.ProjectId, created.ThreadId));

        using var bitmap = new SKBitmap(16, 16);
        using (var canvas = new SKCanvas(bitmap))
            canvas.Clear(SKColors.CornflowerBlue);
        using var encoded = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Jpeg, 80);
        byte[] image = encoded.ToArray();
        var rectangle = new RemoteFrameRectangle(100, 50, 320, 180);
        var sent = await harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Tighten this title",
                new RemoteFrameAttachment(12.34, Convert.ToBase64String(image), rectangle)));
        await started.Task.WaitAsync(s_timeout);

        var attachment = harness.Workspace.Submissions.Single().Attachments.Single();
        Assert.Multiple(() =>
        {
            Assert.That(sent.IsQueued, Is.False);
            Assert.That(attachment.MediaType, Is.EqualTo("image/jpeg"));
            Assert.That(attachment.Label, Is.EqualTo("Frame 12.34 s"));
            Assert.That(attachment.Detail, Is.EqualTo("Rectangle x=100, y=50, width=320, height=180 (scene px)"));
            Assert.That(File.Exists(attachment.Path), Is.True);
            Assert.That(File.ReadAllBytes(attachment.Path), Is.EqualTo(image));
        });
        var message = await harness.NextEventAsync("userMessage");
        JsonElement attachmentJson = message.GetProperty("attachments").EnumerateArray().Single();
        Assert.Multiple(() =>
        {
            Assert.That(message.GetProperty("text").GetString(), Is.EqualTo("Tighten this title"));
            Assert.That(attachmentJson.GetProperty("path").GetString(), Is.EqualTo(attachment.Path));
            Assert.That(attachmentJson.GetProperty("label").GetString(), Is.EqualTo("Frame 12.34 s"));
            Assert.That(attachmentJson.GetProperty("detail").GetString(), Is.EqualTo(attachment.Detail));
            Assert.That(attachmentJson.GetProperty("isImage").GetBoolean(), Is.True);
        });

        int invalid = await CodeOfAsync(harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Bad frame",
                new RemoteFrameAttachment(1, Convert.ToBase64String(image), new RemoteFrameRectangle(-1, 0, 10, 10)))));
        Assert.That(invalid, Is.EqualTo(RemoteErrorCodes.InvalidParams));
        int notJpeg = await CodeOfAsync(harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Not a JPEG",
                new RemoteFrameAttachment(1, Convert.ToBase64String("hello"u8.ToArray())))));
        Assert.That(notJpeg, Is.EqualTo(RemoteErrorCodes.InvalidParams));
        int truncated = await CodeOfAsync(harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Truncated JPEG",
                new RemoteFrameAttachment(1, Convert.ToBase64String(
                    [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0xFF, 0xD9])))));
        Assert.That(truncated, Is.EqualTo(RemoteErrorCodes.InvalidParams));
        int tooLarge = await CodeOfAsync(harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Too large frame",
                new RemoteFrameAttachment(1, Convert.ToBase64String(new byte[RemoteThreadWriteMethods.MaxFrameJpegBytes + 1])))));
        Assert.That(tooLarge, Is.EqualTo(RemoteErrorCodes.InvalidParams));
        Assert.That(harness.Workspace.Submissions, Has.Count.EqualTo(1), "invalid frames are rejected before a turn starts");
        await harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.CancelTurn,
            new RemoteThreadParams(harness.ProjectId, created.ThreadId));
        await harness.NextEventAsync("turnCancelled");
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Workspace.Runtime.GetActiveThreads().Count == 0);
    }

    [AvaloniaTest]
    public async Task A_permission_the_desktop_shows_is_answered_from_the_phone()
    {
        await using var harness = await Harness.StartAsync();
        using var tab = harness.Workspace.CreateWorkspace(harness.Workspace.Editor);
        await tab.InitializeAsync();
        AgentPermissionDecision? decided = null;
        harness.Workspace.Bridge.Script = async (request, cancellationToken)
            => decided = await harness.Workspace.Bridge.AskPermissionAsync(request, "Write a file", null, cancellationToken,
                options: [new(AgentPermissionDecision.AllowOnce, "Allow"), new(AgentPermissionDecision.RejectOnce, "Reject")]);

        tab.Prompt = "Prepare a title card";
        Task sending = tab.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.HasActivePermission);
        AgentPermissionItem card = tab.ActivePermission!;
        string threadId = tab.SelectedThread!.Id.ToString("D");
        string requestId = await harness.SubscribeAndFindRequestAsync(threadId, "permissionRequested");

        int notOffered = await CodeOfAsync(harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.RespondPermission,
            new RemotePermissionResponseParams(harness.ProjectId, threadId, requestId, RemotePermissionDecision.AllowAlways)));
        Assert.That(notOffered, Is.EqualTo(RemoteErrorCodes.InvalidParams), "the request does not offer it");
        await harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.RespondPermission,
            new RemotePermissionResponseParams(harness.ProjectId, threadId, requestId, RemotePermissionDecision.AllowOnce));
        await sending.WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(decided, Is.EqualTo(AgentPermissionDecision.AllowOnce));
            Assert.That(tab.HasActivePermission, Is.False);
            Assert.That(card.IsPending, Is.False);
            Assert.That(card.ResolutionText, Is.EqualTo($"{AgentStrings.AllowOnce} · Write a file"), "the card shows the phone's answer");
            Assert.That(tab.Timeline.OfType<AgentPermissionItem>().Single(), Is.SameAs(card));
        });
        int again = await CodeOfAsync(harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.RespondPermission,
            new RemotePermissionResponseParams(harness.ProjectId, threadId, requestId, RemotePermissionDecision.RejectOnce)));
        Assert.That(again, Is.EqualTo(RemoteErrorCodes.RequestNotPending), "a second answer is refused");
    }

    [AvaloniaTest]
    public async Task A_permission_answered_on_the_desktop_is_refused_on_the_phone()
    {
        await using var harness = await Harness.StartAsync();
        using var tab = harness.Workspace.CreateWorkspace(harness.Workspace.Editor);
        await tab.InitializeAsync();
        AgentPermissionDecision? decided = null;
        harness.Workspace.Bridge.Script = async (request, cancellationToken)
            => decided = await harness.Workspace.Bridge.AskPermissionAsync(request, "Write a file", null, cancellationToken);

        tab.Prompt = "Prepare a title card";
        Task sending = tab.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.HasActivePermission);
        string threadId = tab.SelectedThread!.Id.ToString("D");
        string requestId = await harness.SubscribeAndFindRequestAsync(threadId, "permissionRequested");

        // A number the decision enum does not name is refused, not read as a decision the session remembers.
        int unnamed = await CodeOfAsync(harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.RespondPermission,
            new JsonObject { ["projectId"] = harness.ProjectId, ["threadId"] = threadId, ["requestId"] = requestId, ["decision"] = 99 }));
        Assert.Multiple(() =>
        {
            Assert.That(unnamed, Is.EqualTo(RemoteErrorCodes.InvalidParams));
            Assert.That(tab.ActivePermission!.IsPending, Is.True, "the refused answer leaves the request pending");
        });
        tab.ActivePermission!.Respond(AgentPermissionDecision.RejectOnce);
        var resolved = await harness.NextEventAsync("permissionResolved");
        Assert.That(resolved.GetProperty("decision").GetString(), Is.EqualTo("rejectOnce"), "the phone sees the desktop's answer");
        int code = await CodeOfAsync(harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.RespondPermission,
            new RemotePermissionResponseParams(harness.ProjectId, threadId, requestId, RemotePermissionDecision.AllowOnce)));
        await sending.WaitAsync(s_timeout);
        Assert.Multiple(() =>
        {
            Assert.That(code, Is.EqualTo(RemoteErrorCodes.RequestNotPending));
            Assert.That(decided, Is.EqualTo(AgentPermissionDecision.RejectOnce));
        });
    }

    [AvaloniaTest]
    public async Task A_phone_turn_shows_in_the_open_agent_tab_and_its_question_is_answered_from_the_phone()
    {
        await using var harness = await Harness.StartAsync();
        IReadOnlyDictionary<string, string[]>? answered = null;
        harness.Workspace.Bridge.Script = async (request, cancellationToken)
            => answered = await harness.Workspace.Bridge.AskQuestionAsync(request,
                [new AgentQuestion("color", "Which color?", [new("Blue"), new("Red")]), new AgentQuestion("label", "Name?")],
                cancellationToken);
        var created = await harness.RequestAsync<RemoteThreadCreated>(RemoteThreadWriteMethods.Create,
            new RemoteThreadCreateParams(harness.ProjectId, "codex"));
        using var tab = harness.Workspace.CreateWorkspace(harness.Workspace.Editor);
        await tab.InitializeAsync();
        await tab.SelectThreadAsync((await harness.Workspace.Runtime.ListThreadsAsync(harness.ProjectFile)).Single());

        await harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Pick a color"));
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.HasActiveQuestion);
        AgentQuestionItem card = tab.ActiveQuestion!;
        Assert.Multiple(() =>
        {
            Assert.That(tab.IsRunning, Is.True, "the tab shows the phone's turn live");
            Assert.That(tab.Timeline.OfType<AgentUserItem>().Select(item => item.Text), Is.EqualTo(new[] { "Pick a color" }));
            Assert.That(harness.Workspace.Submissions.Single().Editor, Is.SameAs(harness.Workspace.Editor),
                "the turn works in the open tab's editor");
        });

        string requestId = await harness.SubscribeAndFindRequestAsync(created.ThreadId, "userQuestionRequested");
        // The protocol's options let a null answer through; it is refused before it reaches the card and the agent.
        foreach (JsonNode? answer in new JsonNode?[] { null, new JsonArray((JsonNode?)null) })
        {
            int refused = await CodeOfAsync(harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.AnswerQuestion,
                new JsonObject
                {
                    ["projectId"] = harness.ProjectId,
                    ["threadId"] = created.ThreadId,
                    ["requestId"] = requestId,
                    ["answers"] = new JsonObject { ["color"] = answer }
                }));
            Assert.Multiple(() =>
            {
                Assert.That(refused, Is.EqualTo(RemoteErrorCodes.InvalidParams));
                Assert.That(card.IsPending, Is.True);
            });
        }
        await harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.AnswerQuestion,
            new RemoteQuestionAnswerParams(harness.ProjectId, created.ThreadId, requestId,
                new Dictionary<string, string[]> { ["color"] = ["Red"] }));
        await HeadlessTestHelpers.WaitUntilAsync(() => !tab.IsRunning);
        Assert.Multiple(() =>
        {
            Assert.That(answered!["color"], Is.EqualTo(new[] { "Red" }));
            Assert.That(answered.ContainsKey("label"), Is.False, "a question left out is skipped");
            Assert.That(card.IsPending, Is.False);
            Assert.That(card.ResolutionText, Is.EqualTo($"{AgentStrings.Answered} · Red"), "the card shows the phone's answer");
        });
        int again = await CodeOfAsync(harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.AnswerQuestion,
            new RemoteQuestionAnswerParams(harness.ProjectId, created.ThreadId, requestId, new Dictionary<string, string[]>())));
        Assert.That(again, Is.EqualTo(RemoteErrorCodes.RequestNotPending));
    }

    [AvaloniaTest]
    public async Task A_phone_message_works_in_the_newest_agent_tab_not_the_windows_first_editor()
    {
        await using var harness = await Harness.StartAsync();
        IEditorContext older = Mock.Of<IEditorContext>();
        harness.Sources.Editor = older;
        var created = await harness.RequestAsync<RemoteThreadCreated>(RemoteThreadWriteMethods.Create,
            new RemoteThreadCreateParams(harness.ProjectId, "codex"));
        using var olderTab = harness.Workspace.CreateWorkspace(older);
        await olderTab.InitializeAsync();
        using var newerTab = harness.Workspace.CreateWorkspace(harness.Workspace.Editor);
        await newerTab.InitializeAsync();

        await harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Hello"));
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Workspace.Submissions.Count == 1);
        Assert.That(harness.Workspace.Submissions.Single().Editor, Is.SameAs(harness.Workspace.Editor),
            "the turn works in the newest Agent tab's editor, as a message with no tab of its own does");
    }

    [AvaloniaTest]
    public async Task A_message_to_a_project_no_window_has_loaded_is_refused()
    {
        await using var harness = await Harness.StartAsync();
        var created = await harness.RequestAsync<RemoteThreadCreated>(RemoteThreadWriteMethods.Create,
            new RemoteThreadCreateParams(harness.ProjectId, "codex"));
        harness.Sources.IsLoaded = false;

        int code = await CodeOfAsync(harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Hello")));
        Assert.Multiple(() =>
        {
            Assert.That(code, Is.EqualTo(RemoteErrorCodes.ProjectNotOpen));
            Assert.That(harness.Workspace.Submissions, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task Another_computer_changes_and_deletes_threads()
    {
        await using var harness = await Harness.StartAsync(isComputer: true);
        AgentProviderDescriptor codex = harness.Workspace.GetProviders().Single();
        AgentThreadMetadata thread = await harness.Workspace.Runtime.CreateThreadAsync(harness.ProjectFile, codex, "Titles");
        AgentThreadMetadata other = await harness.Workspace.Runtime.CreateThreadAsync(harness.ProjectFile, codex, "Cuts");
        string id = thread.Id.ToString("D");

        RemoteThreadSummary edited = await harness.RequestAsync<RemoteThreadSummary>(RemoteThreadWriteMethods.Edit,
            new RemoteThreadEditParams(harness.ProjectId, id, Title: " Captions ", IsPinned: true, PermissionMode: RemotePermissionMode.FullAccess));
        thread = (await harness.Workspace.Runtime.ListThreadsAsync(harness.ProjectFile)).Single(known => known.Id == thread.Id);
        Assert.Multiple(() =>
        {
            Assert.That((edited.Title, edited.IsPinned, edited.PermissionMode), Is.EqualTo(("Captions", true, (RemotePermissionMode?)RemotePermissionMode.FullAccess)));
            Assert.That((thread.Title, thread.IsPinned, thread.PermissionMode), Is.EqualTo(("Captions", true, AgentPermissionMode.FullAccess)));
        });

        // Only what is named changes.
        await harness.RequestAsync<RemoteThreadSummary>(RemoteThreadWriteMethods.Edit, new RemoteThreadEditParams(harness.ProjectId, id, IsArchived: true));
        await harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.Delete, new RemoteThreadParams(harness.ProjectId, other.Id.ToString("D")));
        thread = (await harness.Workspace.Runtime.ListThreadsAsync(harness.ProjectFile)).Single();
        Assert.That((thread.Title, thread.IsPinned, thread.IsArchived), Is.EqualTo(("Captions", true, true)));

        Assert.That(await CodeOfAsync(harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.Edit,
            new RemoteThreadEditParams(harness.ProjectId, id, Title: " "))), Is.EqualTo(RemoteErrorCodes.InvalidParams));
        Assert.That(await CodeOfAsync(harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.Delete,
            new RemoteThreadParams(harness.ProjectId, other.Id.ToString("D")))), Is.EqualTo(RemoteErrorCodes.ThreadNotFound));
    }

    // It has to know the turn before anything of it is told. The same message again, as when the answer was lost, begins nothing.
    [AvaloniaTest]
    public async Task Another_computer_names_the_turn_of_its_message()
    {
        await using var harness = await Harness.StartAsync(isComputer: true);
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Workspace.Bridge.Script = (_, cancellationToken) => end.Task.WaitAsync(cancellationToken);
        AgentThreadMetadata thread = await harness.Workspace.Runtime.CreateThreadAsync(harness.ProjectFile, harness.Workspace.GetProviders().Single(), "Titles");
        string turn = Guid.NewGuid().ToString("D");
        var message = new RemoteThreadSendParams(harness.ProjectId, thread.Id.ToString("D"), "Make it red", TurnId: turn);

        RemoteThreadSent sent = await harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send, message);
        RemoteThreadSent again = await harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send, message);
        Assert.Multiple(() =>
        {
            Assert.That(sent, Is.EqualTo(new RemoteThreadSent(turn)));
            Assert.That(again, Is.EqualTo(sent));
        });
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Workspace.Submissions.Count > 0);
        Assert.That(harness.Workspace.Submissions, Has.Count.EqualTo(1));

        // Its name is not one of the things that a turn works with, which do not change under it.
        RemoteThreadSummary renamed = await harness.RequestAsync<RemoteThreadSummary>(RemoteThreadWriteMethods.Edit,
            new RemoteThreadEditParams(harness.ProjectId, thread.Id.ToString("D"), Title: "Colors"));
        Assert.That((renamed.Title, renamed.State), Is.EqualTo(("Colors", RemoteAgentState.Working)));
        Assert.That(await CodeOfAsync(harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.Edit,
            new RemoteThreadEditParams(harness.ProjectId, thread.Id.ToString("D"), PermissionMode: RemotePermissionMode.FullAccess))), Is.EqualTo(RemoteErrorCodes.ThreadBusy));

        // Also once the turn is over.
        end.SetResult();
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Workspace.Runtime.GetActiveThreads().Count == 0);
        Assert.That(await harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send, message), Is.EqualTo(sent));
        Assert.That(harness.Workspace.Submissions, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task A_phone_cannot_change_threads()
    {
        await using var harness = await Harness.StartAsync();
        AgentThreadMetadata thread = await harness.Workspace.Runtime.CreateThreadAsync(harness.ProjectFile, harness.Workspace.GetProviders().Single(), "Titles");

        Assert.That(await CodeOfAsync(harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.Delete,
            new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D")))), Is.EqualTo(RemoteErrorCodes.CapabilityNotNegotiated));
    }

    [AvaloniaTest]
    public async Task Another_computer_stops_a_background_command_of_a_thread()
    {
        await using var harness = await Harness.StartAsync(isComputer: true);
        AgentThreadMetadata thread = await harness.Workspace.Runtime.CreateThreadAsync(
            harness.ProjectFile, harness.Workspace.GetProviders().Single(), "Render");
        harness.Workspace.Bridge.Script = (request, _) =>
        {
            harness.Workspace.Bridge.Emit(new AgentToolCallStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "render", "Bash",
                IsBackground: true));
            harness.Workspace.Bridge.Emit(new AgentBackgroundWorkChanged(request.ThreadId, null, DateTimeOffset.UtcNow,
                [new AgentBackgroundCall(request.TurnId, "render")], WaitsForTurn: false));
            return Task.CompletedTask;
        };
        RemoteThreadSent sent = await harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, thread.Id.ToString("D"), "Render it"));
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Workspace.Runtime.GetBackgroundWork(thread.Id) is not null);

        (Guid Thread, Guid Turn, string ToolCall)? stopped = null;
        harness.Workspace.Bridge.StopTask = (stoppedThread, stoppedTurn, toolCall) =>
        {
            stopped = (stoppedThread, stoppedTurn, toolCall);
            return AgentBackgroundStopResult.Requested;
        };
        var request = new RemoteThreadBackgroundStopParams(harness.ProjectId, thread.Id.ToString("D"), sent.TurnId!, "render");
        RemoteBackgroundStopResult result = await harness.RequestAsync<RemoteBackgroundStopResult>(
            RemoteThreadWriteMethods.StopBackgroundTask, request);
        int badTurn = await CodeOfAsync(harness.RequestAsync<RemoteBackgroundStopResult>(
            RemoteThreadWriteMethods.StopBackgroundTask, request with { TurnId = "turn" }));
        int badTool = await CodeOfAsync(harness.RequestAsync<RemoteBackgroundStopResult>(
            RemoteThreadWriteMethods.StopBackgroundTask, request with { ToolCallId = " " }));

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(RemoteBackgroundStopResult.Requested));
            Assert.That(stopped, Is.EqualTo((thread.Id, Guid.Parse(sent.TurnId!), "render")));
            Assert.That(badTurn, Is.EqualTo(RemoteErrorCodes.InvalidParams));
            Assert.That(badTool, Is.EqualTo(RemoteErrorCodes.InvalidParams));
        });
    }

    [AvaloniaTest]
    public async Task Another_computer_hears_why_a_background_command_is_not_stopped()
    {
        await using var harness = await Harness.StartAsync(isComputer: true);
        AgentThreadMetadata thread = await harness.Workspace.Runtime.CreateThreadAsync(
            harness.ProjectFile, harness.Workspace.GetProviders().Single(), "Render");
        harness.Workspace.Bridge.Script = (request, _) =>
        {
            harness.Workspace.Bridge.Emit(new AgentToolCallStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "render", "Bash",
                IsBackground: true));
            harness.Workspace.Bridge.Emit(new AgentBackgroundWorkChanged(request.ThreadId, null, DateTimeOffset.UtcNow,
                [new AgentBackgroundCall(request.TurnId, "render")], WaitsForTurn: false));
            return Task.CompletedTask;
        };
        RemoteThreadSent sent = await harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, thread.Id.ToString("D"), "Render it"));
        // The command goes on after its turn.
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Workspace.Runtime.GetBackgroundWork(thread.Id) is not null
            && harness.Workspace.Runtime.GetActiveThreads().Count == 0);
        var asked = new List<string>();
        harness.Workspace.Bridge.StopTask = (_, _, toolCall) =>
        {
            asked.Add(toolCall);
            return AgentBackgroundStopResult.Unsupported;
        };

        var request = new RemoteThreadBackgroundStopParams(harness.ProjectId, thread.Id.ToString("D"), sent.TurnId!, "render");
        RemoteBackgroundStopResult unsupported = await harness.RequestAsync<RemoteBackgroundStopResult>(
            RemoteThreadWriteMethods.StopBackgroundTask, request);
        // No such command runs, so the agent is not asked.
        RemoteBackgroundStopResult unavailable = await harness.RequestAsync<RemoteBackgroundStopResult>(
            RemoteThreadWriteMethods.StopBackgroundTask, request with { ToolCallId = "another" });

        Assert.Multiple(() =>
        {
            Assert.That(unsupported, Is.EqualTo(RemoteBackgroundStopResult.Unsupported));
            Assert.That(unavailable, Is.EqualTo(RemoteBackgroundStopResult.Unavailable));
            Assert.That(asked, Is.EqualTo(new[] { "render" }));
        });
    }

    [AvaloniaTest]
    public async Task A_phone_cannot_stop_a_background_command()
    {
        await using var harness = await Harness.StartAsync();
        Assert.That(await CodeOfAsync(harness.RequestAsync<RemoteBackgroundStopResult>(RemoteThreadWriteMethods.StopBackgroundTask,
            new RemoteThreadBackgroundStopParams(harness.ProjectId, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), "render"))),
            Is.EqualTo(RemoteErrorCodes.CapabilityNotNegotiated));
    }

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

    // An Agent tab host on the test bridge, served by a RemoteControlService to a phone that may read and act on threads.
    private sealed class Harness : IAsyncDisposable
    {
        private readonly List<IAsyncDisposable> _owned = [];
        private readonly Channel<JsonElement> _events = Channel.CreateUnbounded<JsonElement>();
        private readonly HashSet<string> _subscribed = [];
        private RemoteControlService _service = null!;
        private RemoteConnection _connection;

        public AgentTabTestWorkspace Workspace { get; } = new() { DefaultPermissionMode = AgentPermissionMode.Supervised };

        public HostSources Sources { get; private set; } = null!;

        public string ProjectFile => Workspace.ProjectPath;

        public string ProjectId { get; private set; } = null!;

        // isComputer is set for another computer in place of the phone.
        public static async Task<Harness> StartAsync(bool isComputer = false)
        {
            var harness = new Harness();
            harness._owned.Add(harness.Workspace);
            Guid id = Guid.NewGuid();
            harness.ProjectId = id.ToString("D");
            File.WriteAllText(harness.ProjectFile, new JsonObject { ["Id"] = id.ToString(), ["items"] = new JsonArray() }.ToJsonString());
            var api = RemoteTestPhone.CreateApi();
            harness._owned.Add(api);
            harness.Sources = new HostSources(harness.Workspace);
            harness._service = new RemoteControlService(api, new NotificationService(),
                Path.Combine(harness.Workspace.Root, "remote"), harness.Sources);
            harness._owned.Insert(0, harness._service);
            var phone = RemoteIdentity.Create();
            await RemoteTestPhone.StartAsync(harness._service, phone, isComputer);
            var client = RemoteTestPhone.CreateClient(harness._service, phone,
                [RemoteProjectMethods.Capability, RemoteThreadMethods.Capability, RemoteThreadWriteMethods.Capability,
                    RemoteThreadWriteMethods.FrameCapability, RemoteThreadWriteMethods.EditCapability, RemoteThreadWriteMethods.BackgroundCapability],
                (_, method, parameters) =>
                {
                    if (method != RemoteThreadMethods.Event)
                        return;
                    var events = parameters!.Value.Deserialize<RemoteThreadEvents>(RemoteJson.Options)!;
                    foreach (RemoteTimelineEntry entry in events.Events)
                        harness._events.Writer.TryWrite(entry.Event);
                });
            harness._owned.Insert(0, client);
            harness._connection = await RemoteTestPhone.ConnectAsync(harness._service, client);
            await harness.RequestAsync<RemoteProjectList>(RemoteProjectMethods.List, null);
            return harness;
        }

        public async Task<T> RequestAsync<T>(string method, object? parameters)
        {
            JsonElement? element = parameters is null ? null : JsonSerializer.SerializeToElement(parameters, RemoteJson.Options);
            JsonElement result = await _connection.Session.RequestAsync(method, element).WaitAsync(s_timeout);
            return result.ValueKind == JsonValueKind.Null ? default! : result.Deserialize<T>(RemoteJson.Options)!;
        }

        // The next event of the subscribed threads of the type, skipping the others.
        public async Task<JsonElement> NextEventAsync(string type)
        {
            while (true)
            {
                JsonElement entry = await _events.Reader.ReadAsync().AsTask().WaitAsync(s_timeout);
                if (entry.GetProperty("type").GetString() == type)
                    return entry;
            }
        }

        // Subscribes to the thread, as a phone does to show it, and reads the request's ID from its event.
        public async Task<string> SubscribeAndFindRequestAsync(string threadId, string type)
        {
            if (_subscribed.Add(threadId))
                await RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, new RemoteThreadParams(ProjectId, threadId));
            JsonElement requested = await NextEventAsync(type);
            return requested.GetProperty("request").GetProperty("requestId").GetString()!;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (IAsyncDisposable owned in _owned)
                await owned.DisposeAsync();
        }
    }

    // One project on the test workspace's runtime, loaded in a window with the workspace as its Agent tab host.
    private sealed class HostSources(AgentTabTestWorkspace workspace) : IRemoteProjectSources, IRemoteThreadSource, IRemoteAgentHosts
    {
        public bool IsLoaded { get; set; } = true;

        // The editor the window hands the thread write methods: its first open editor of the project.
        public IEditorContext? Editor { get; set; }

        public event Action<string?>? Changed { add { } remove { } }

        public Task<IReadOnlyList<string>> GetRecentProjectsAsync() => Task.FromResult<IReadOnlyList<string>>([workspace.ProjectPath]);

        public Task<IReadOnlyList<string>> GetOpenProjectsAsync() => Task.FromResult<IReadOnlyList<string>>([]);

        public IReadOnlyList<AgentThreadActivity> GetActiveThreads() => workspace.Runtime.GetActiveThreads();

        public Task<IReadOnlyList<AgentThreadMetadata>> ListThreadsAsync(string file, CancellationToken cancellationToken)
            => workspace.Runtime.ListThreadsAsync(file, cancellationToken);

        public string GetThumbnailPath(string file) => file + ".png";

        public Task<IReadOnlyList<AgentTimelineEvent>> LoadTimelineAsync(string file, Guid threadId, CancellationToken cancellationToken)
            => workspace.Runtime.LoadTimelineAsync(file, threadId, cancellationToken);

        public Task<AgentThreadObservation> ObserveThreadAsync(string file, Guid threadId, Action<AgentTimelineEvent> observer,
            Action<AgentThreadRewound>? onRewound, CancellationToken cancellationToken)
            => workspace.Runtime.ObserveThreadAsync(file, threadId, observer, onRewound, cancellationToken);

        public Task<T> RunWithAgentHostAsync<T>(string? projectFile, bool requireLoaded,
            Func<IAgentWorkspaceHost, IEditorContext?, Task<T>> action, CancellationToken cancellationToken)
        {
            if (requireLoaded && !IsLoaded)
                throw new RemoteRpcException(RemoteErrorCodes.ProjectNotOpen, "The project is not loaded.");
            return Dispatcher.UIThread.InvokeAsync(() => action(workspace, Editor));
        }
    }
}
