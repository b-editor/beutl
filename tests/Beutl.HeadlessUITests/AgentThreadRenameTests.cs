using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Moq;

namespace Beutl.HeadlessUITests;

public sealed class AgentThreadRenameTests
{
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
                Workspace.ThreadSessions.MoveScenes(File, path => Path.Combine(Folder, Path.GetRelativePath(folder, path)));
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
