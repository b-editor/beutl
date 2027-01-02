using System.Text.Json;
using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Moq;

namespace Beutl.HeadlessUITests;

public sealed class AgentThreadRenameTests
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Drafts_keep_the_moved_files_after_a_restart(bool live)
    {
        await using var setup = await Renaming.StartAsync();
        string before = Path.Combine(Path.GetDirectoryName(setup.File)!, "notes.txt");
        File.WriteAllText(before, "notes");
        var thread = await setup.Workspace.Runtime.CreateThreadAsync(setup.File,
            setup.Workspace.ProviderDescriptors[0], "Other", AgentPermissionMode.Auto);
        string key = AgentDraftStore.Key(thread.Id);
        var draft = new AgentDraft("Draft", [new(before)]);
        if (live)
            await setup.Sessions.SaveDraftByKeyAsync(key, draft);
        else
            await new AgentDraftStore(setup.Workspace.Root).SaveByKeyAsync(setup.File, key, draft);

        string after = Path.Combine(setup.Workspace.Root, "After", "notes.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(after)!);
        File.Move(before, after);
        setup.Rename(project: true);
        setup.Sessions.AttachEditor(setup.Editor("A"));
        setup.EndReopening();
        await setup.FinishAsync();
        var current = await setup.Sessions.LoadDraftByKeyAsync(key, CancellationToken.None);
        Assert.That(current.Draft!.Attachments.Single().Path, Is.EqualTo(after));

        await using var reopened = new AgentThreadSessionHub(setup.Workspace.Root);
        var restored = await reopened.ForProject(setup.File).LoadDraftByKeyAsync(key, CancellationToken.None);
        Assert.That(restored.Draft!.Attachments.Single().Path, Is.EqualTo(after));
    }

    // B goes to C and then A to B, before the drafts are written. Each file follows only its own move.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Drafts_follow_each_of_several_renames_once(bool live)
    {
        await using var setup = await Renaming.StartAsync();
        string folder = Path.GetDirectoryName(setup.File)!;
        string a = Path.Combine(folder, "a.txt"), b = Path.Combine(folder, "b.txt"), c = Path.Combine(folder, "c.txt");
        File.WriteAllText(a, "a");
        File.WriteAllText(b, "b");
        string key = AgentDraftStore.DefaultDraftKey;
        var store = new AgentDraftStore(setup.Workspace.Root);
        var draft = new AgentDraft("Draft", [new(a), new(b)]);
        await (live ? setup.Sessions.SaveDraftByKeyAsync(key, draft) : store.SaveByKeyAsync(setup.File, key, draft));

        File.Move(b, c);
        setup.Workspace.ThreadSessions.MoveScenes(setup.File, path => path == b ? c : null);
        File.Move(a, b);
        setup.Workspace.ThreadSessions.MoveScenes(setup.File, path => path == a ? b : null);
        setup.Sessions.AttachEditor(setup.Editor("A"));
        setup.EndReopening();
        await setup.FinishAsync();

        var current = await setup.Sessions.LoadDraftByKeyAsync(key, CancellationToken.None);
        var stored = await store.LoadByKeyAsync(setup.File, key);
        Assert.That(current.Draft!.Attachments.Select(file => file.Path), Is.EqualTo(new[] { b, c }));
        Assert.That(stored.Draft!.Attachments.Select(file => file.Path), Is.EqualTo(new[] { b, c }));
    }

    [AvaloniaTest]
    public async Task Relative_image_paths_follow_a_renamed_folder_inside_the_project()
    {
        await using var setup = await Renaming.StartAsync();
        AgentThreadController controller = setup.Controller;
        string folder = Path.GetDirectoryName(setup.File)!;
        string before = Path.Combine(folder, "One"), after = Path.Combine(folder, "Two");
        Directory.CreateDirectory(before);
        File.WriteAllBytes(Path.Combine(before, "frame.png"), Convert.FromBase64String(Png));
        controller.Transcript.ApplyEntry(new AgentAssistantMessageCompleted(
            controller.ThreadId, controller.ActiveTurnId, DateTimeOffset.UtcNow, "![frame](One/frame.png)", "reply"));

        Directory.Move(before, after);
        setup.Workspace.ThreadSessions.MoveScenes(setup.File, path =>
            path.StartsWith(before + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? Path.Combine(after, Path.GetRelativePath(before, path)) : null);

        string? expected = AgentUiImageSource.Resolve(Path.Combine(after, "frame.png"), null);
        Assert.That(expected, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(controller.Timeline.OfType<AgentAssistantItem>().Single().Images.SingleOrDefault()?.Path, Is.EqualTo(expected));
            Assert.That(AgentUiImageSource.Resolve("One/frame.png", folder, setup.Sessions.MovedFiles), Is.EqualTo(expected));
        });

        // Neither a path out of the project nor one that leads out of it is followed.
        string outside = Path.Combine(setup.Workspace.Root, "outside.png");
        File.WriteAllBytes(outside, Convert.FromBase64String(Png));
        var leaving = new AgentMovedFiles();
        leaving.Add(path => path == Path.Combine(folder, "gone.png") ? outside : null);
        var entering = new AgentMovedFiles();
        entering.Add(path => path == Path.Combine(setup.Workspace.Root, "gone.png") ? Path.Combine(after, "frame.png") : null);
        Assert.That(AgentMarkdownLocalPath.Resolve("gone.png", folder, leaving), Is.Null);
        Assert.That(AgentMarkdownLocalPath.Resolve("../gone.png", folder, entering), Is.Null);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task New_cards_resolve_images_from_the_current_directory(bool project)
    {
        await using var setup = await Renaming.StartAsync();
        setup.Rename(project);
        setup.Sessions.AttachEditor(setup.Editor("A"));
        setup.EndReopening();
        var controller = setup.Controller;
        var file = Path.Combine(Path.GetDirectoryName(setup.File)!, "frame.png");
        File.WriteAllBytes(file, Convert.FromBase64String(Png));
        controller.Transcript.ApplyEntry(new AgentToolCallStarted(controller.ThreadId, controller.ActiveTurnId, DateTimeOffset.UtcNow, "render", "render_still"));
        var card = controller.Timeline.OfType<AgentToolItem>().Last();
        var resolved = AgentUiImageSource.Resolve("frame.png", card.ProjectDirectory);
        var expected = AgentUiImageSource.Resolve(file, card.ProjectDirectory);
        Assert.That(expected, Is.Not.Null);
        Assert.That(resolved, Is.EqualTo(expected));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Images_shown_before_the_rename_follow_their_files(bool absolute)
    {
        await using var setup = await Renaming.StartAsync();
        AgentThreadController controller = setup.Controller;
        Guid thread = controller.ThreadId;
        Guid? turn = controller.ActiveTurnId;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string before = Path.Combine(Path.GetDirectoryName(setup.File)!, "frame.png");
        File.WriteAllBytes(before, Convert.FromBase64String(Png));
        string image = absolute ? before : "frame.png";
        string envelope = JsonSerializer.Serialize(new
        {
            isSuccess = true,
            value = new { uiVersion = 1, surface = AgentUiSurfaceCodec.ToJsonElement(new AgentUiSurface("card", "Card", new AgentUiTextNode("Text"))) }
        });
        AgentTimelineEvent[] entries =
        [
            new AgentUserMessage(thread, turn, now, "Look", [new(before, "frame.png", "image/png", null, true)],
                Notes: [new AgentReviewNote(Guid.NewGuid(), 0, ImagePath: before)]),
            new AgentAssistantMessageCompleted(thread, turn, now, $"![frame]({image})", "reply"),
            new AgentToolCallStarted(thread, turn, now, "render", "render_still"),
            new AgentToolCallCompleted(thread, turn, now, "render", AgentToolStatus.Completed, [new AgentToolOutput("image", Uri: new Uri(before).AbsoluteUri)]),
            new AgentToolCallStarted(thread, turn, now, "card", "mcp__beutl__present_ui", "beutl"),
            new AgentToolCallCompleted(thread, turn, now, "card", AgentToolStatus.Completed, [new AgentToolOutput("text", envelope)])
        ];
        foreach (AgentTimelineEvent entry in entries)
            controller.Transcript.ApplyEntry(entry);

        string after = Path.Combine(setup.Workspace.Root, "After", "frame.png");
        Directory.CreateDirectory(Path.GetDirectoryName(after)!);
        File.Move(before, after);
        setup.Rename(project: true);
        setup.EndReopening();

        string? expected = AgentUiImageSource.Resolve(after, null);
        Assert.That(expected, Is.Not.Null);
        void Check(IEnumerable<AgentTimelineItemViewModel> items)
        {
            AgentUserItem user = items.OfType<AgentUserItem>().Last();
            AgentToolItem tool = items.OfType<AgentToolItem>().Single(item => item.ToolCallId == "render");
            AgentSurfaceItem card = items.OfType<AgentSurfaceItem>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(user.Entry.Attachments![0].Path, Is.EqualTo(after));
                Assert.That(user.Attachments[0].Preview?.Path, Is.EqualTo(after));
                Assert.That(user.Notes[0].Picture?.Path, Is.EqualTo(after));
                Assert.That(items.OfType<AgentAssistantItem>().Single().Images.SingleOrDefault()?.Path, Is.EqualTo(expected));
                Assert.That(tool.Images.SingleOrDefault()?.Path, Is.EqualTo(after));
                Assert.That(AgentUiImageSource.Resolve(image, tool.ProjectDirectory, tool.MovedFiles), Is.EqualTo(expected));
                Assert.That(AgentUiImageSource.Resolve(image, card.ProjectDirectory, card.MovedFiles), Is.EqualTo(expected));
            });
        }

        Check(controller.Timeline);
        // As when the thread is read again.
        controller.Transcript.Restore(entries);
        Check(controller.Timeline);
    }

    [AvaloniaTest]
    public async Task Files_of_queued_messages_and_drafts_follow_the_rename()
    {
        await using var setup = await Renaming.StartAsync();
        string before = Path.Combine(Path.GetDirectoryName(setup.File)!, "notes.txt");
        File.WriteAllText(before, "notes");
        AgentContextMention mention = new(AgentContextMentionKind.File, "notes.txt", Path: before);
        var message = new AgentQueuedMessage(setup.Editor("A"), setup.Queued.Provider, "Third", includeSceneContext: true,
            [new(before, "notes.txt", "text/plain", null, false)], [], [mention]);
        await setup.Controller.SubmitAsync(message);
        await setup.Sessions.SaveDraftByKeyAsync(AgentDraftStore.DefaultDraftKey, new AgentDraft("Draft", [new(before)], Mentions: [mention]));

        string after = Path.Combine(setup.Workspace.Root, "After", "notes.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(after)!);
        File.Move(before, after);
        setup.Rename(project: true);
        setup.Sessions.AttachEditor(setup.Editor("A"));
        setup.EndReopening();
        await setup.FinishAsync();

        AgentDraft? draft = (await setup.Sessions.LoadDraftByKeyAsync(AgentDraftStore.DefaultDraftKey, CancellationToken.None)).Draft;
        Assert.Multiple(() =>
        {
            Assert.That(message.Mentions![0].Path, Is.EqualTo(after));
            Assert.That(setup.Workspace.Submissions[^1].Attachments.Single().Path, Is.EqualTo(after));
            Assert.That(draft!.Attachments.Single().Path, Is.EqualTo(after));
            Assert.That(draft.Mentions![0].Path, Is.EqualTo(after));
        });
    }

    // The runtime refuses a turn under the new name while the session of the old one closes.
    [AvaloniaTest]
    public async Task A_queued_message_waits_for_the_session_before_the_rename_to_close()
    {
        await using var workspace = new AgentTabTestWorkspace();
        string before = WriteProject(workspace.Root, "Before");
        string after = Path.Combine(workspace.Root, "After", "After.bep");
        AgentProviderDescriptor provider = workspace.ProviderDescriptors[0];
        AgentThreadMetadata thread = await workspace.Runtime.CreateThreadAsync(before, provider, "Thread", AgentPermissionMode.Auto);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = (turn, token) =>
        {
            if (turn.Text != "First") return Task.CompletedTask;
            started.TrySetResult();
            return finish.Task.WaitAsync(token);
        };
        workspace.Bridge.SessionClosing = closing.Task;

        AgentThreadController controller = workspace.ThreadSessions.ForProject(before).GetOrCreate(workspace, thread.Id);
        Task run = controller.SubmitAsync(Message(provider, "First"));
        try
        {
            await started.Task.WaitAsync(TestLimits.Hang);
            await controller.SubmitAsync(Message(provider, "Second"));
            Directory.CreateDirectory(Path.GetDirectoryName(after)!);
            File.Move(before, after);
            workspace.ThreadSessions.FollowRename(before, after);
            finish.SetResult();

            await HeadlessTestHelpers.WaitUntilAsync(() => Closed(workspace) == 1, TestLimits.Hang, "The old session did not close.");
            await Task.Delay(200);
            HeadlessTestHelpers.Settle();
            Assert.That(workspace.Submissions.Select(submission => submission.Prompt), Is.EqualTo(new[] { "First" }));
        }
        finally
        {
            closing.TrySetResult();
        }

        await run.WaitAsync(TestLimits.Hang);
        Assert.Multiple(() =>
        {
            Assert.That(controller.Diagnostic, Is.Null);
            Assert.That(controller.QueuedMessages, Is.Empty);
            Assert.That(workspace.Submissions.Select(submission => submission.Prompt), Is.EqualTo(new[] { "First", "Second" }));
        });
        Assert.That((await workspace.Runtime.LoadTimelineAsync(after, thread.Id)).OfType<AgentTurnCompleted>().Count(), Is.EqualTo(2));
    }

    [AvaloniaTest]
    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public async Task A_queued_message_finds_its_scene_in_whichever_order_the_tabs_come_back(bool renamesProject, bool ownFirst)
    {
        await using var setup = await Renaming.StartAsync();
        setup.Rename(renamesProject);
        IEditorContext own = setup.Editor("A"), other = setup.Editor("B");
        foreach (IEditorContext editor in ownFirst ? new[] { own, other } : [other, own])
            setup.Sessions.AttachEditor(editor);
        Assert.That(setup.Queued.Editor, Is.SameAs(own));

        setup.EndReopening();
        await setup.FinishAsync();
        Assert.That(setup.Workspace.Submissions[^1].Prompt, Is.EqualTo("Second"));
        Assert.That(setup.Workspace.Submissions[^1].Editor, Is.SameAs(own));
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_queued_message_waits_while_only_the_tab_of_another_scene_is_back(bool renamesProject)
    {
        await using var setup = await Renaming.StartAsync();
        setup.Rename(renamesProject);
        IEditorContext own = setup.Editor("A");
        setup.Sessions.AttachEditor(setup.Editor("B"));
        setup.Finish.SetResult();
        try
        {
            await Task.Delay(200);
            HeadlessTestHelpers.Settle();
            Assert.That(setup.Workspace.Submissions.Select(submission => submission.Prompt), Is.EqualTo(new[] { "First" }));
            setup.Sessions.AttachEditor(own);
        }
        finally
        {
            setup.EndReopening();
        }

        await setup.Run.WaitAsync(TestLimits.Hang);
        Assert.That(setup.Workspace.Submissions[^1].Prompt, Is.EqualTo("Second"));
        Assert.That(setup.Workspace.Submissions[^1].Editor, Is.SameAs(own));
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_queued_message_goes_to_its_scene_without_an_Agent_tab(bool renamesProject)
    {
        await using var setup = await Renaming.StartAsync();
        IEditorContext? own = null;
        setup.Workspace.ThreadSessions.SetReopening(setup.File, true, scene => (true, Equals(scene, setup.Queued.Scene) ? own : null));
        setup.Rename(renamesProject);
        own = setup.Editor("A");
        setup.Sessions.AttachEditor(setup.Editor("B"));
        setup.EndReopening();

        await setup.FinishAsync();
        Assert.That(setup.Workspace.Submissions[^1].Prompt, Is.EqualTo("Second"));
        Assert.That(setup.Workspace.Submissions[^1].Editor, Is.SameAs(own));
    }

    [AvaloniaTest]
    public async Task A_queued_message_whose_scene_has_no_editor_is_kept()
    {
        await using var setup = await Renaming.StartAsync();
        setup.Workspace.ThreadSessions.SetReopening(setup.File, true, _ => (true, null));
        setup.Rename(project: true);
        setup.Sessions.AttachEditor(setup.Editor("B"));
        setup.EndReopening();

        await setup.FinishAsync();
        Assert.That(setup.Workspace.Submissions.Select(submission => submission.Prompt), Is.EqualTo(new[] { "First" }));
        Assert.That(setup.Controller.QueuedMessages, Is.EqualTo(new[] { setup.Queued }));
        Assert.That(setup.Controller.Diagnostic, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task A_message_that_waits_for_the_project_can_be_stopped()
    {
        await using var setup = await Renaming.StartAsync();
        setup.Rename(project: true);
        setup.Finish.SetResult();
        await HeadlessTestHelpers.WaitUntilAsync(() => setup.Controller.QueuedMessages.Count == 0, TestLimits.Hang, "The message did not leave the queue.");

        await setup.Controller.StopAsync();
        await setup.Run.WaitAsync(TestLimits.Hang);
        Assert.That(setup.Workspace.Submissions.Select(submission => submission.Prompt), Is.EqualTo(new[] { "First" }));
        Assert.That(setup.Controller.QueuedMessages, Is.EqualTo(new[] { setup.Queued }));
    }

    // A turn runs, and a message for scene A waits behind it.
    private sealed class Renaming : IAsyncDisposable
    {
        public AgentTabTestWorkspace Workspace { get; } = new();
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string File { get; private set; } = "";
        public AgentThreadController Controller { get; private set; } = null!;
        public AgentQueuedMessage Queued { get; private set; } = null!;
        public Task Run { get; private set; } = null!;
        public AgentProjectThreadSessions Sessions => Workspace.ThreadSessions.ForProject(File);
        private string Folder => Path.GetDirectoryName(File)!;

        public static async Task<Renaming> StartAsync()
        {
            var setup = new Renaming();
            setup.File = WriteProject(setup.Workspace.Root, "Before");
            AgentProviderDescriptor provider = setup.Workspace.ProviderDescriptors[0];
            AgentThreadMetadata thread = await setup.Workspace.Runtime.CreateThreadAsync(setup.File, provider, "Thread", AgentPermissionMode.Auto);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            setup.Workspace.Bridge.Script = (turn, token) =>
            {
                if (turn.Text != "First") return Task.CompletedTask;
                started.TrySetResult();
                return setup.Finish.Task.WaitAsync(token);
            };
            IEditorContext editor = setup.Editor("A");
            setup.Sessions.AttachEditor(editor);
            setup.Controller = setup.Sessions.GetOrCreate(setup.Workspace, thread.Id);
            setup.Run = setup.Controller.SubmitAsync(new(editor, provider, "First", includeSceneContext: true, [], [], null));
            await started.Task.WaitAsync(TestLimits.Hang);
            setup.Queued = new(editor, provider, "Second", includeSceneContext: true, [], [], null);
            await setup.Controller.SubmitAsync(setup.Queued);
            setup.Workspace.ThreadSessions.SetReopening(setup.File, true);
            setup.Sessions.DetachEditor(editor);
            return setup;
        }

        public IEditorContext Editor(string scene)
        {
            var context = new Mock<IEditorContext>();
            var document = new Scene { Name = { Value = scene }, Uri = UriHelper.CreateFromPath(Path.Combine(Folder, scene + ".scene")) };
            context.SetupGet(editor => editor.Object).Returns(document);
            return context.Object;
        }

        public void Rename(bool project)
        {
            if (project)
            {
                string before = File, folder = Folder;
                File = Path.Combine(Workspace.Root, "After", "After.bep");
                Directory.CreateDirectory(Folder);
                System.IO.File.Move(before, File);
                Workspace.ThreadSessions.FollowRename(before, File);
                Workspace.ThreadSessions.SetReopening(File, true);
                Workspace.ThreadSessions.MoveScenes(File, path => path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? Path.Combine(Folder, Path.GetRelativePath(folder, path)) : null);
            }
            else
            {
                Workspace.ThreadSessions.MoveScenes(File, path => path.EndsWith("B.scene") ? Path.Combine(Folder, "C.scene") : null);
            }
        }

        public void EndReopening() => Workspace.ThreadSessions.SetReopening(File, false);

        public Task FinishAsync()
        {
            Finish.TrySetResult();
            return Run.WaitAsync(TestLimits.Hang);
        }

        public async ValueTask DisposeAsync()
        {
            EndReopening();
            Finish.TrySetResult();
            await Workspace.DisposeAsync();
        }
    }

    private static int Closed(AgentTabTestWorkspace workspace)
    {
        lock (workspace.Bridge.ClosedSessions)
            return workspace.Bridge.ClosedSessions.Count;
    }

    private static AgentQueuedMessage Message(AgentProviderDescriptor provider, string text)
        => new(null, provider, text, includeSceneContext: false, [], [], null);

    private static string WriteProject(string root, string name)
    {
        Guid id = Guid.NewGuid();
        string file = Path.Combine(root, name, name + ".bep");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, $$"""{"Id":"{{id}}","Name":"","items":[],"$type":"[Beutl.Core]Beutl:Project"}""");
        return file;
    }
}
