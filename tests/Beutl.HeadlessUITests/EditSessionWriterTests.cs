using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// Writers that are not the user's gesture wait for its edit session and then run in order (#2874).
[NonParallelizable]
[TestFixture]
public class EditSessionWriterTests
{
    [AvaloniaTest]
    public async Task An_element_batch_waits_for_the_open_edit_session()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("session-adder");
        EditSession session = editor.HistoryManager.BeginEdit("Drag");

        ValueTask<ElementAddResult> adding = editor.GetRequiredService<IElementAdder>().AddAsync([new ElementDescription(
            MediaTime.Zero, MediaTime.FromSeconds(1), 0, new ElementSource.EngineObject(() => new RectShape()))],
            CancellationToken.None);
        await HeadlessTestHelpers.WaitUntilAsync(() => editor.HistoryManager.QueuedEditCount == 1, TimeSpan.FromSeconds(60));
        Assert.That(editor.Scene.Children, Is.Empty);

        session.Complete();
        ElementAddResult result = await adding.AsTask().WaitAsync(TimeSpan.FromMinutes(1));
        Assert.That(result.IsSuccess, Is.True);
        Assert.That(editor.Scene.Children, Has.Count.EqualTo(1));
    }

    // A tool's batch waits for the user's drag and is still the agent's: the drag's end does not record it (#6670).
    [AvaloniaTest]
    public async Task An_element_batch_of_an_agent_that_waits_for_a_drag_is_recorded_as_the_agents()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("session-adder-origin");
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid(), Guid.NewGuid());
        EditSession session = editor.HistoryManager.BeginEdit("Drag");
        using (session.Enter())
            editor.Scene.Name.Value = "Renamed while dragging";

        ValueTask<ElementAddResult> adding;
        using (HistoryOriginScope.Enter(agent))
        {
            adding = editor.GetRequiredService<IElementAdder>().AddAsync([new ElementDescription(
                MediaTime.Zero, MediaTime.FromSeconds(1), 0, new ElementSource.EngineObject(() => new RectShape()))],
                CancellationToken.None);
        }

        await HeadlessTestHelpers.WaitUntilAsync(() => editor.HistoryManager.QueuedEditCount == 1, TimeSpan.FromSeconds(60));

        session.Complete();
        ElementAddResult result = await adding.AsTask().WaitAsync(TimeSpan.FromMinutes(1));
        Assert.That(result.IsSuccess, Is.True);

        HistoryTransaction[] transactions = editor.HistoryManager.GetUndoTransactionsSnapshot();
        Assert.Multiple(() =>
        {
            Assert.That(transactions[^2].DisplayName, Is.EqualTo("Drag"));
            Assert.That(transactions[^2].Origin, Is.EqualTo(HistoryOrigin.User));
            Assert.That(transactions[^1].DisplayName, Is.EqualTo(CommandNames.AddElement));
            Assert.That(transactions[^1].Origin, Is.EqualTo(agent));
        });
    }

    [AvaloniaTest]
    public async Task An_MCP_edit_waits_for_the_open_edit_session_and_a_read_does_not()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("session-mcp");
        var binding = new EditViewModelLiveBinding(editor);
        bool edited = false;
        bool read = false;
        EditSession session = editor.HistoryManager.BeginEdit("Drag");

        Task editing = Task.Run(() => binding.InvokeEdit(() => edited = true, TimeSpan.FromSeconds(60), CancellationToken.None));
        await HeadlessTestHelpers.WaitUntilAsync(() => editor.HistoryManager.QueuedEditCount == 1, TimeSpan.FromSeconds(60));
        await Task.Run(() => binding.Invoke(() => read = true)).WaitAsync(TimeSpan.FromMinutes(1));
        ValueTask<int> undo = binding.ExecuteHistoryMutationAsync(_ => false, history => history.UndoCount, sessionWait: TimeSpan.FromMinutes(1));
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(read, Is.True);
            Assert.That(edited, Is.False);
            Assert.That(undo.IsCompleted, Is.False);
        });

        session.Complete();
        await editing.WaitAsync(TimeSpan.FromMinutes(1));
        await undo.AsTask().WaitAsync(TimeSpan.FromMinutes(1));
        Assert.That(edited, Is.True);
    }

    [AvaloniaTest]
    public async Task An_MCP_edit_fails_with_user_editing_when_the_session_outlasts_its_deadline()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("session-mcp-deadline");
        var binding = new EditViewModelLiveBinding(editor);
        bool edited = false;
        EditSession session = editor.HistoryManager.BeginEdit("Drag");

        Task editing = Task.Run(() => binding.InvokeEdit(() => edited = true, TimeSpan.FromSeconds(0.1), CancellationToken.None));
        await HeadlessTestHelpers.WaitUntilAsync(() => editing.IsCompleted, TimeSpan.FromSeconds(60));
        session.Complete();
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(editing.Exception?.InnerException, Is.TypeOf<UserEditingException>());
            Assert.That(edited, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task A_version_control_transition_waits_for_the_open_edit_session()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("session-restore");
        EditSession session = editor.HistoryManager.BeginEdit("Drag");

        Task waiting = TestShell.Editor.ActiveWorkspace.Value.WaitForEditSessionsAsync();
        HeadlessTestHelpers.Settle();
        Assert.That(waiting.IsCompleted, Is.False);

        session.Cancel();
        await waiting.WaitAsync(TimeSpan.FromMinutes(1));
    }
}
