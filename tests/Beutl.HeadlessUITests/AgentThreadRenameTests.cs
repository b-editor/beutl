using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Testing.Headless;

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
