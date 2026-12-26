using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class HistoryToolsTests
{
    [Test]
    public async Task Undo_reverts_the_last_apply_edit_and_redo_restores_it()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        (AgentToolkitTestSession session, EditTools edits, HistoryTools history) = CreateTools(scene);
        using AgentToolkitTestSession ownedSession = session;
        MediaTime original = element.Start.Value;

        ToolResult<ApplyEditResponse> apply = edits.ApplyEdit(
            patch: StartPatch(element, MediaTime.FromSeconds(7)),
            schemaVersion: SchemaVersion.Current
        );
        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Assert.That(scene.Children.Single().Start.Value, Is.EqualTo(MediaTime.FromSeconds(7)));

        ToolResult<HistoryStateResponse> undo = await history.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(undo.IsSuccess, Is.True, undo.Error?.Message);
            Assert.That(undo.Value!.Applied, Has.Count.EqualTo(1));
            Assert.That(scene.Children.Single().Start.Value, Is.EqualTo(original));
            Assert.That(undo.Value.CanRedo, Is.True);
        });

        ToolResult<HistoryStateResponse> redo = await history.Redo();
        Assert.Multiple(() =>
        {
            Assert.That(redo.IsSuccess, Is.True, redo.Error?.Message);
            Assert.That(redo.Value!.Applied, Has.Count.EqualTo(1));
            Assert.That(scene.Children.Single().Start.Value, Is.EqualTo(MediaTime.FromSeconds(7)));
        });
    }

    [Test]
    public async Task Undo_walks_back_multiple_transactions_and_stops_when_the_stack_empties()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        (AgentToolkitTestSession session, EditTools edits, HistoryTools history) = CreateTools(scene);
        using AgentToolkitTestSession ownedSession = session;
        MediaTime original = element.Start.Value;

        foreach (int seconds in new[] { 4, 5, 6 })
        {
            ToolResult<ApplyEditResponse> apply = edits.ApplyEdit(
                patch: StartPatch(element, MediaTime.FromSeconds(seconds)),
                schemaVersion: SchemaVersion.Current
            );
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        }

        // More steps than transactions: undo must drain what exists and report the shortfall
        // instead of failing, so a caller can back out "everything I just did" in one call.
        ToolResult<HistoryStateResponse> undo = await history.Undo(steps: 10);

        Assert.Multiple(() =>
        {
            Assert.That(undo.IsSuccess, Is.True, undo.Error?.Message);
            Assert.That(undo.Value!.Applied, Has.Count.EqualTo(3));
            Assert.That(undo.Value.CanUndo, Is.False);
            Assert.That(undo.Value.UndoCount, Is.EqualTo(0));
            Assert.That(undo.Value.Message, Does.Contain("the stack emptied first"));
            Assert.That(scene.Children.Single().Start.Value, Is.EqualTo(original));
        });
    }

    [Test]
    public async Task Undo_reverts_the_entry_it_names_when_an_edit_is_uncommitted()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        (AgentToolkitTestSession session, EditTools edits, HistoryTools history) = CreateTools(scene);
        using AgentToolkitTestSession ownedSession = session;
        MediaTime original = element.Start.Value;
        edits.ApplyEdit(patch: StartPatch(element, MediaTime.FromSeconds(7)), schemaVersion: SchemaVersion.Current);
        element.Start.Value = MediaTime.FromSeconds(9);
        Assert.That(session.History.HasPendingOperations, Is.True);

        ToolResult<HistoryStateResponse> undo = await history.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(undo.IsSuccess, Is.True, undo.Error?.Message);
            Assert.That(undo.Value!.Applied, Has.Count.EqualTo(1));
            Assert.That(element.Start.Value, Is.EqualTo(original));
            Assert.That(undo.Value.UndoCount, Is.Zero);
        });
    }

    [Test]
    public async Task Undo_on_an_empty_history_succeeds_and_reports_that_nothing_moved()
    {
        Scene scene = CreateSceneWithElement(out _);
        (AgentToolkitTestSession session, _, HistoryTools history) = CreateTools(scene);
        using AgentToolkitTestSession ownedSession = session;

        ToolResult<HistoryStateResponse> undo = await history.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(undo.IsSuccess, Is.True, undo.Error?.Message);
            Assert.That(undo.Value!.Applied, Is.Empty);
            Assert.That(undo.Value.CanUndo, Is.False);
            Assert.That(undo.Value.Message, Does.Contain("Nothing to undo"));
        });
    }

    [Test]
    public async Task Read_history_names_the_next_undo_without_changing_the_scene()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        (AgentToolkitTestSession session, EditTools edits, HistoryTools history) = CreateTools(scene);
        using AgentToolkitTestSession ownedSession = session;

        edits.ApplyEdit(patch: StartPatch(element, MediaTime.FromSeconds(9)), schemaVersion: SchemaVersion.Current);

        ToolResult<HistoryStateResponse> state = await history.ReadHistory();

        Assert.Multiple(() =>
        {
            Assert.That(state.IsSuccess, Is.True, state.Error?.Message);
            Assert.That(state.Value!.Applied, Is.Empty);
            Assert.That(state.Value.CanUndo, Is.True);
            Assert.That(state.Value.UndoCount, Is.EqualTo(1));
            Assert.That(state.Value.NextUndo, Is.Not.Null);
            Assert.That(scene.Children.Single().Start.Value, Is.EqualTo(MediaTime.FromSeconds(9)));
        });
    }

    [Test]
    public async Task A_new_edit_after_undo_clears_the_redo_stack()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        (AgentToolkitTestSession session, EditTools edits, HistoryTools history) = CreateTools(scene);
        using AgentToolkitTestSession ownedSession = session;

        edits.ApplyEdit(patch: StartPatch(element, MediaTime.FromSeconds(4)), schemaVersion: SchemaVersion.Current);
        await history.Undo();
        edits.ApplyEdit(patch: StartPatch(element, MediaTime.FromSeconds(5)), schemaVersion: SchemaVersion.Current);

        ToolResult<HistoryStateResponse> redo = await history.Redo();

        Assert.Multiple(() =>
        {
            Assert.That(redo.IsSuccess, Is.True, redo.Error?.Message);
            Assert.That(redo.Value!.Applied, Is.Empty);
            Assert.That(redo.Value.Message, Does.Contain("Nothing to redo"));
            Assert.That(scene.Children.Single().Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task History_move_reports_the_post_move_snapshot_from_the_same_dispatch(bool redo)
    {
        Scene scene = CreateSceneWithElement(out Element element);
        using var session = new DispatchingTestSession(scene);
        AgentSessionManager manager = TestSessions.CreateManager(session);
        var edits = new EditTools(manager);
        var history = new HistoryTools(manager);

        edits.ApplyEdit(patch: StartPatch(element, MediaTime.FromSeconds(4)), schemaVersion: SchemaVersion.Current);
        if (redo)
        {
            await history.Undo();
        }

        int dispatchesBeforeMove = session.InvokeCount;
        session.AfterNextInvoke = () =>
            session.History.ExecuteInTransaction(
                () => element.Length.Value = MediaTime.FromSeconds(3),
                "Human edit after history move"
            );

        ToolResult<HistoryStateResponse> move = redo ? await history.Redo() : await history.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(move.IsSuccess, Is.True, move.Error?.Message);
            Assert.That(move.Value!.Applied, Has.Count.EqualTo(1));
            Assert.That(move.Value.CanUndo, Is.EqualTo(redo));
            Assert.That(move.Value.UndoCount, Is.EqualTo(redo ? 1 : 0));
            Assert.That(move.Value.NextUndo, redo ? Is.Not.Null : Is.Null);
            Assert.That(move.Value.CanRedo, Is.EqualTo(!redo));
            Assert.That(move.Value.RedoCount, Is.EqualTo(redo ? 0 : 1));
            Assert.That(move.Value.NextRedo, redo ? Is.Null : Is.Not.Null);
            Assert.That(session.InvokeCount - dispatchesBeforeMove, Is.EqualTo(1));

            // The hook proves a later editor transaction really did land after the returned
            // point-in-time snapshot; it must not leak into the history response.
            Assert.That(session.History.UndoCount, Is.EqualTo(redo ? 2 : 1));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        });
    }

    [Test]
    public async Task Live_undo_stops_playback_before_mutating_history()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        using RecordingPipeline recording = RecordingPipeline.Create(scene);
        var binding = new PlaybackSensitiveLiveBinding(scene, recording.History);
        AgentSessionManager manager = CreateLiveManager(binding);
        var history = new HistoryTools(manager);
        recording.History.ExecuteInTransaction(
            () => element.Start.Value = MediaTime.FromSeconds(7),
            "edit before live undo"
        );
        binding.IsPlaying = true;

        ToolResult<HistoryStateResponse> undo = await history.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(undo.IsSuccess, Is.True, undo.Error?.Message);
            Assert.That(binding.IsPlaying, Is.False);
            Assert.That(binding.PauseCount, Is.EqualTo(1));
            Assert.That(binding.GuardedInvocationCount, Is.EqualTo(1));
            Assert.That(binding.HistoryMutatedWhilePlaying, Is.False);
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        });
    }

    [Test]
    public async Task Live_undo_fails_with_user_editing_while_a_gesture_holds_history()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        using RecordingPipeline recording = RecordingPipeline.Create(scene);
        var binding = new PlaybackSensitiveLiveBinding(scene, recording.History);
        var history = new HistoryTools(CreateLiveManager(binding));
        recording.History.ExecuteInTransaction(
            () => element.Start.Value = MediaTime.FromSeconds(7),
            "edit before the gesture"
        );
        using EditSession gesture = recording.History.BeginEdit("Drag");

        ToolResult<HistoryStateResponse> undo = await history.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(undo.Error?.Code, Is.EqualTo(ErrorCode.UserEditing));
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(7)));
        });
    }

    [Test]
    public async Task Live_read_history_pauses_before_flushing_pending_work()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        using RecordingPipeline recording = RecordingPipeline.Create(scene);
        var binding = new PlaybackSensitiveLiveBinding(scene, recording.History) { IsPlaying = true };
        AgentSessionManager manager = CreateLiveManager(binding);
        var history = new HistoryTools(manager);
        element.Start.Value = MediaTime.FromSeconds(7);
        Assert.That(recording.History.HasPendingOperations, Is.True);

        ToolResult<HistoryStateResponse> state = await history.ReadHistory();

        Assert.Multiple(() =>
        {
            Assert.That(state.IsSuccess, Is.True, state.Error?.Message);
            Assert.That(binding.IsPlaying, Is.False);
            Assert.That(binding.PauseCount, Is.EqualTo(1));
            Assert.That(binding.PendingWorkFlushedWhilePlaying, Is.False);
            Assert.That(binding.GuardedInvocationCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Live_timeline_edit_waits_for_playback_to_drain_before_flushing_or_editing()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        using RecordingPipeline recording = RecordingPipeline.Create(scene);
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var binding = new PlaybackSensitiveLiveBinding(scene, recording.History)
        {
            IsPlaying = true,
            PlaybackDrain = drain.Task,
        };
        var configuration = new GlobalConfiguration();
        var timeline = new TimelineEditTools(
            CreateLiveManager(binding),
            configuration,
            new DecoderRegistry(configuration.ExtensionConfig)
        );
        element.Start.Value = MediaTime.FromSeconds(1.25);
        bool flushed = false;
        using IDisposable subscription = recording.History.BeforeMutation.Subscribe(_ => flushed = true);

        Task<ToolResult<TimelineEditResponse>> split = timeline
            .SplitElements([element.Id.Value.ToString()], 2)
            .AsTask();
        bool completedBeforeDrain = split.IsCompleted;
        bool flushedBeforeDrain = flushed;
        int clipsBeforeDrain = scene.Children.Count;
        drain.SetResult();
        ToolResult<TimelineEditResponse> result = await split;

        Assert.Multiple(() =>
        {
            Assert.That(completedBeforeDrain, Is.False);
            Assert.That(flushedBeforeDrain, Is.False);
            Assert.That(clipsBeforeDrain, Is.EqualTo(1));
            Assert.That(binding.GuardedInvocationCount, Is.EqualTo(1));
            Assert.That(binding.PauseCount, Is.EqualTo(1));
            Assert.That(flushed, Is.True);
            Assert.That(result.Value?.Changed, Is.True, result.Error?.Message);
            Assert.That(scene.Children, Has.Count.EqualTo(2));
            Assert.That(
                recording.History.UndoCount,
                Is.EqualTo(2),
                "Pending work and the split have separate entries."
            );
        });
    }

    [Test]
    public async Task Live_read_history_with_no_pending_work_does_not_stop_playback()
    {
        Scene scene = CreateSceneWithElement(out _);
        using RecordingPipeline recording = RecordingPipeline.Create(scene);
        var binding = new PlaybackSensitiveLiveBinding(scene, recording.History) { IsPlaying = true };
        AgentSessionManager manager = CreateLiveManager(binding);

        ToolResult<HistoryStateResponse> state = await new HistoryTools(manager).ReadHistory();

        Assert.Multiple(() =>
        {
            Assert.That(state.IsSuccess, Is.True, state.Error?.Message);
            Assert.That(binding.IsPlaying, Is.True);
            Assert.That(binding.PauseCount, Is.Zero);
            Assert.That(binding.GuardedInvocationCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Live_multi_step_undo_uses_one_guarded_batch()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        using RecordingPipeline recording = RecordingPipeline.Create(scene);
        var binding = new PlaybackSensitiveLiveBinding(scene, recording.History) { IsPlaying = true };
        AgentSessionManager manager = CreateLiveManager(binding);
        recording.History.ExecuteInTransaction(() => element.Start.Value = MediaTime.FromSeconds(2), "first");
        recording.History.ExecuteInTransaction(() => element.Start.Value = MediaTime.FromSeconds(3), "second");

        ToolResult<HistoryStateResponse> undo = await new HistoryTools(manager).Undo(steps: 2);

        Assert.Multiple(() =>
        {
            Assert.That(undo.IsSuccess, Is.True, undo.Error?.Message);
            Assert.That(undo.Value!.Applied, Has.Count.EqualTo(2));
            Assert.That(binding.GuardedInvocationCount, Is.EqualTo(1));
            Assert.That(binding.PauseCount, Is.EqualTo(1));
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        });
    }

    [Test]
    public async Task Read_history_reports_origins_entries_and_the_callers_view_of_the_stack()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        element.Name.Value = "Title";
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid(), Guid.NewGuid());
        (AgentToolkitTestSession session, EditTools edits, HistoryTools history) = CreateTools(scene);
        using AgentToolkitTestSession ownedSession = session;

        using (HistoryOriginScope.Enter(agent))
        {
            ToolResult<ApplyEditResponse> edit = edits.ApplyEdit(
                patch: StartPatch(element, MediaTime.FromSeconds(4)),
                schemaVersion: SchemaVersion.Current
            );
            Assert.That(edit.IsSuccess, Is.True, edit.Error?.Message);
        }

        element.Length.Value = MediaTime.FromSeconds(5);
        session.History.Commit("User length edit");

        ToolResult<HistoryStateResponse> state;
        using (HistoryOriginScope.Enter(agent))
            state = await history.ReadHistory();

        Assert.Multiple(() =>
        {
            Assert.That(state.IsSuccess, Is.True, state.Error?.Message);
            HistoryStateResponse value = state.Value!;
            Assert.That(value.CallerOrigin?.Kind, Is.EqualTo("agent_turn"));
            Assert.That(value.CallerOrigin?.ThreadId, Is.EqualTo(agent.ThreadId!.Value.ToString("D")));
            Assert.That(value.HasSelfEditInHistory, Is.True);
            Assert.That(value.LastSelfEditId, Is.EqualTo(value.Entries![0].Id));
            Assert.That(value.HasExternalEditsSinceLastSelfEdit, Is.True);
            Assert.That(value.ExternalEditsSinceLastSelfEditCount, Is.EqualTo(1));
            Assert.That(value.Entries, Has.Count.EqualTo(2));
            Assert.That(value.Entries![0].Origin?.Kind, Is.EqualTo("agent_turn"));
            Assert.That(value.Entries[1].Origin?.Kind, Is.EqualTo("user"));
            Assert.That(value.Entries[1].Name, Is.EqualTo("User length edit"));
            Assert.That(value.Entries[1].Timestamp, Is.Not.Null);
            Assert.That(value.NextUndo?.Origin?.Kind, Is.EqualTo("user"));
            Assert.That(
                value.Entries[1].Changes,
                Is.Null,
                "includeChanges defaults to false without sinceLastSelfEdit."
            );
            Assert.That(
                value.Entries[0].OperationCount,
                Is.GreaterThan(0),
                "Every history entry reports its operation count, even without change details."
            );
            Assert.That(value.Entries[1].OperationCount, Is.GreaterThan(0));
        });
    }

    [Test]
    public async Task Read_history_since_last_self_edit_returns_external_changes_with_details()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        element.Name.Value = "Title";
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid());
        (AgentToolkitTestSession session, EditTools edits, HistoryTools history) = CreateTools(scene);
        using AgentToolkitTestSession ownedSession = session;

        using (HistoryOriginScope.Enter(agent))
            edits.ApplyEdit(patch: StartPatch(element, MediaTime.FromSeconds(4)), schemaVersion: SchemaVersion.Current);
        element.Length.Value = MediaTime.FromSeconds(5);
        session.History.Commit("User length edit");

        ToolResult<HistoryStateResponse> state;
        using (HistoryOriginScope.Enter(agent))
            state = await history.ReadHistory(sinceLastSelfEdit: true);

        Assert.Multiple(() =>
        {
            Assert.That(state.IsSuccess, Is.True, state.Error?.Message);
            HistoryStateResponse value = state.Value!;
            Assert.That(value.Entries, Has.Count.EqualTo(1));
            HistoryEntrySummary entry = value.Entries![0];
            Assert.That(entry.Origin?.Kind, Is.EqualTo("user"));
            Assert.That(entry.OperationCount, Is.GreaterThan(0));
            Assert.That(entry.Changes, Is.Not.Null.And.Not.Empty);
            HistoryChangeSummary change = entry.Changes!.First(item => item.Kind == "property");
            Assert.That(change.TargetName, Is.EqualTo("Title"));
            Assert.That(
                change.Property,
                Is.EqualTo(nameof(Element.Length)),
                "The scene's Children prefix is not part of the property name."
            );
            Assert.That(change.OldValue, Is.EqualTo("2s"));
            Assert.That(change.NewValue, Is.EqualTo("5s"));
            Assert.That(change.Description, Does.Contain("Element 'Title'").And.Contain("Length"));
            Assert.That(value.HasExternalEditsSinceLastSelfEdit, Is.True);
            Assert.That(value.ExternalEditsSinceLastSelfEditCount, Is.EqualTo(1));
            Assert.That(value.HasSelfEditInHistory, Is.True);
            Assert.That(value.CallerOrigin?.Kind, Is.EqualTo("agent_turn"));
        });
    }

    [Test]
    public async Task Read_history_since_last_self_edit_is_empty_when_only_the_caller_edited()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid());
        (AgentToolkitTestSession session, EditTools edits, HistoryTools history) = CreateTools(scene);
        using AgentToolkitTestSession ownedSession = session;

        using (HistoryOriginScope.Enter(agent))
            edits.ApplyEdit(patch: StartPatch(element, MediaTime.FromSeconds(4)), schemaVersion: SchemaVersion.Current);

        ToolResult<HistoryStateResponse> state;
        using (HistoryOriginScope.Enter(agent))
            state = await history.ReadHistory(sinceLastSelfEdit: true);

        Assert.Multiple(() =>
        {
            Assert.That(state.IsSuccess, Is.True, state.Error?.Message);
            Assert.That(state.Value!.Entries, Is.Empty);
            Assert.That(state.Value.HasExternalEditsSinceLastSelfEdit, Is.False);
            Assert.That(state.Value.ExternalEditsSinceLastSelfEditCount, Is.Zero);
            Assert.That(state.Value.HasSelfEditInHistory, Is.True);
            Assert.That(state.Value.LastSelfEditId, Is.Not.Null);
        });
    }

    [Test]
    public async Task Read_history_since_last_self_edit_keeps_each_actor_apart()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        var threadA = HistoryOrigin.ForAgentTurn(Guid.NewGuid());
        var threadB = HistoryOrigin.ForAgentTurn(Guid.NewGuid());
        var external = HistoryOrigin.ForExternalMcp("client-1", "Other agent");
        (AgentToolkitTestSession session, EditTools edits, HistoryTools history) = CreateTools(scene);
        using AgentToolkitTestSession ownedSession = session;

        using (HistoryOriginScope.Enter(threadA))
            edits.ApplyEdit(patch: StartPatch(element, MediaTime.FromSeconds(2)), schemaVersion: SchemaVersion.Current);
        element.Length.Value = MediaTime.FromSeconds(3);
        session.History.Commit("User length edit");
        using (HistoryOriginScope.Enter(threadB))
            edits.ApplyEdit(patch: StartPatch(element, MediaTime.FromSeconds(3)), schemaVersion: SchemaVersion.Current);
        using (HistoryOriginScope.Enter(external))
            edits.ApplyEdit(patch: StartPatch(element, MediaTime.FromSeconds(4)), schemaVersion: SchemaVersion.Current);

        ToolResult<HistoryStateResponse> state;
        using (HistoryOriginScope.Enter(threadA))
            state = await history.ReadHistory(sinceLastSelfEdit: true);

        Assert.Multiple(() =>
        {
            Assert.That(state.IsSuccess, Is.True, state.Error?.Message);
            Assert.That(
                state.Value!.Entries!.Select(entry => entry.Origin!.Kind),
                Is.EqualTo(new[] { "user", "agent_turn", "external_mcp" })
            );
            Assert.That(state.Value.ExternalEditsSinceLastSelfEditCount, Is.EqualTo(3));
            Assert.That(state.Value.LastSelfEditId, Is.Not.Null);
        });

        ToolResult<HistoryStateResponse> otherView;
        using (HistoryOriginScope.Enter(threadB))
            otherView = await history.ReadHistory(sinceLastSelfEdit: true);
        Assert.That(
            otherView.Value!.Entries!.Select(entry => entry.Origin!.Kind),
            Is.EqualTo(new[] { "external_mcp" }),
            "A later thread of the same stack sees only what followed its own edit."
        );
    }

    [Test]
    public async Task Read_history_since_last_self_edit_ignores_edits_older_than_the_callers_last_edit()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        element.Name.Value = "Title";
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid());
        (AgentToolkitTestSession session, EditTools edits, HistoryTools history) = CreateTools(scene);
        using AgentToolkitTestSession ownedSession = session;

        // The user edits before the agent's first edit, so it predates everything the agent did.
        element.Length.Value = MediaTime.FromSeconds(3);
        session.History.Commit("User setup edit");

        using (HistoryOriginScope.Enter(agent))
            edits.ApplyEdit(patch: StartPatch(element, MediaTime.FromSeconds(4)), schemaVersion: SchemaVersion.Current);

        // The user undoes the agent's edit and branches with a replacement edit.
        Assert.That(session.History.Undo(), Is.True);
        element.Name.Value = "Renamed by the user";
        session.History.Commit("User rename");

        ToolResult<HistoryStateResponse> state;
        using (HistoryOriginScope.Enter(agent))
            state = await history.ReadHistory(sinceLastSelfEdit: true);

        Assert.Multiple(() =>
        {
            Assert.That(state.IsSuccess, Is.True, state.Error?.Message);
            HistoryStateResponse value = state.Value!;
            Assert.That(
                value.Entries!.Select(entry => entry.Name),
                Is.EqualTo(new[] { "User rename" }),
                "The pre-existing edit from before the caller's last edit is not new work."
            );
            Assert.That(value.ExternalEditsSinceLastSelfEditCount, Is.EqualTo(1));
            Assert.That(value.HasExternalEditsSinceLastSelfEdit, Is.True);
            Assert.That(
                value.HasSelfEditInHistory,
                Is.False,
                "The branched undo took the caller's edit off the undo stack."
            );
            Assert.That(value.LastSelfEditId, Is.Null);
            Assert.That(value.Message, Does.Contain("no longer on the undo stack"));
        });
    }

    [Test]
    public async Task File_session_edits_are_stamped_as_file_session_origin()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        string projectPath = Path.Combine(TestWorkspace.CreateDirectory(), "origin.bep");
        using FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(projectPath, 640, 360, new Rational(30), TimeSpan.FromSeconds(2))
        );
        var history = new HistoryTools(TestSessions.CreateManager(session));

        session.Invoke(() => session.Scene.Name.Value = "Renamed");
        session.History.Commit("Rename the scene");

        ToolResult<HistoryStateResponse> state = await history.ReadHistory(sinceLastSelfEdit: true);

        Assert.Multiple(() =>
        {
            Assert.That(state.IsSuccess, Is.True, state.Error?.Message);
            Assert.That(state.Value!.CallerOrigin?.Kind, Is.EqualTo("file_session"));
            Assert.That(state.Value.CallerOrigin?.SessionId, Is.EqualTo(session.SessionId));
            Assert.That(state.Value.Entries, Is.Empty);
            Assert.That(state.Value.HasSelfEditInHistory, Is.True);
        });
    }

    [Test]
    public async Task File_session_edits_keep_the_external_client_that_asked()
    {
        using var source = new FileSessionSource(TestFonts.Manager);
        string projectPath = Path.Combine(TestWorkspace.CreateDirectory(), "origin-client.bep");
        using FileEditingSession session = TestWorkspace.CreateFileSession(
            source,
            new ProjectCreateOptions(projectPath, 640, 360, new Rational(30), TimeSpan.FromSeconds(2))
        );
        var history = new HistoryTools(TestSessions.CreateManager(session));
        var external = HistoryOrigin.ForExternalMcp("client-7", "Claude Desktop");

        using (HistoryOriginScope.Enter(external))
            session.Invoke(() => session.Scene.Name.Value = "Renamed");
        session.History.Commit("Rename the scene");

        HistoryTransaction transaction = session.History.GetUndoTransactionsSnapshot().Single();
        ToolResult<HistoryStateResponse> state;
        using (HistoryOriginScope.Enter(external))
            state = await history.ReadHistory(sinceLastSelfEdit: true);

        Assert.Multiple(() =>
        {
            Assert.That(transaction.Origin.Kind, Is.EqualTo(HistoryOriginKind.FileSession));
            Assert.That(transaction.Origin.SessionId, Is.EqualTo(session.SessionId));
            Assert.That(transaction.Origin.ClientId, Is.EqualTo("client-7"));
            Assert.That(transaction.Origin.ClientName, Is.EqualTo("Claude Desktop"));
            Assert.That(state.Value!.CallerOrigin?.SessionId, Is.EqualTo(session.SessionId));
            Assert.That(state.Value.Entries, Is.Empty, "The file session recognizes the client's own edit.");
        });
    }

    [Test]
    public void A_nested_object_edit_keeps_its_own_target_and_names_the_owning_element()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        element.Name.Value = "Title";
        var translate = new TranslateTransform { Name = { Value = "Shift" } };
        element.AddObject(new RectShape { Name = { Value = "Card" }, Transform = { Value = translate } });
        using RecordingPipeline recording = RecordingPipeline.Create(scene);

        translate.X.Value = 12;
        recording.History.Commit("Move the card");

        HistoryTransaction transaction = recording.History.GetUndoTransactionsSnapshot().Single();
        HistoryChangeSummary change = HistoryChangeSummarizer
            .Summarize(transaction, scene)
            .Single(item =>
                item.TargetId == translate.Id.Value.ToString("D")
                && item.Property?.EndsWith(nameof(TranslateTransform.X), StringComparison.Ordinal) == true
            );

        Assert.Multiple(() =>
        {
            Assert.That(
                change.TargetId,
                Is.EqualTo(translate.Id.Value.ToString("D")),
                "The edit happened on the transform, not on the element that owns it."
            );
            Assert.That(change.TargetType, Is.EqualTo(nameof(TranslateTransform)));
            Assert.That(change.TargetName, Is.EqualTo("Shift"));
            Assert.That(change.ElementId, Is.EqualTo(element.Id.Value.ToString("D")));
            Assert.That(change.ElementName, Is.EqualTo("Title"));
        });
    }

    [Test]
    public void A_replaced_nested_object_keeps_the_writes_made_inside_it()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        var shape = new RectShape { Name = { Value = "Card" }, Transform = { Value = new TranslateTransform() } };
        element.AddObject(shape);
        using RecordingPipeline recording = RecordingPipeline.Create(scene);

        var replacement = new TranslateTransform { Name = { Value = "Shift" } };
        shape.Transform.Value = replacement;
        replacement.X.Value = 12;
        recording.History.Commit("Replace the transform and move it");

        HistoryTransaction transaction = recording.History.GetUndoTransactionsSnapshot().Single();
        IReadOnlyList<HistoryChangeSummary> changes = HistoryChangeSummarizer.Summarize(transaction, scene);

        Assert.Multiple(() =>
        {
            Assert.That(
                changes.Any(change =>
                    change.Property?.EndsWith(nameof(RectShape.Transform), StringComparison.Ordinal) == true
                ),
                Is.True,
                "The replacement itself is reported."
            );
            HistoryChangeSummary move = changes.Single(change =>
                change.TargetId == replacement.Id.Value.ToString("D")
                && change.Property?.EndsWith(nameof(TranslateTransform.X), StringComparison.Ordinal) == true
            );
            Assert.That(move.OldValue, Is.EqualTo("0"));
            Assert.That(
                move.NewValue,
                Is.EqualTo("12"),
                "A write inside a genuinely replaced object is part of the same edit, not an equal-copy swap."
            );
        });
    }

    [Test]
    public void An_element_added_to_and_removed_from_scene_children_keeps_the_collection_summary()
    {
        Scene scene = CreateSceneWithElement(out _);
        using RecordingPipeline recording = RecordingPipeline.Create(scene);
        var added = new Element
        {
            Name = { Value = "Added" },
            Start = { Value = MediaTime.FromSeconds(1) },
            Length = { Value = MediaTime.FromSeconds(2) },
        };

        scene.Children.Add(added);
        recording.History.Commit("Add the element");
        HistoryChangeSummary add = HistoryChangeSummarizer
            .Summarize(recording.History.GetUndoTransactionsSnapshot().Single(), scene)
            .Single(change => change.Kind == "added");

        scene.Children.Remove(added);
        recording.History.Commit("Remove the element");
        HistoryChangeSummary remove = HistoryChangeSummarizer
            .Summarize(recording.History.GetUndoTransactionsSnapshot()[^1], scene)
            .Single(change => change.Kind == "removed");

        Assert.Multiple(() =>
        {
            Assert.That(add.Property, Is.EqualTo(nameof(Scene.Children)));
            Assert.That(
                add.TargetId,
                Is.EqualTo(scene.Id.Value.ToString("D")),
                "The collection belongs to the scene, not to an element."
            );
            Assert.That(add.Items, Has.Some.Contains(added.Id.Value.ToString("D")));
            Assert.That(remove.Items, Has.Some.Contains(added.Id.Value.ToString("D")));
        });
    }

    [Test]
    public async Task Read_history_since_last_self_edit_does_not_report_an_earlier_gesture_with_a_higher_id()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid());
        (AgentToolkitTestSession session, EditTools edits, HistoryTools history) = CreateTools(scene);
        using AgentToolkitTestSession ownedSession = session;

        // BeginEdit allocates a gesture transaction with a higher Id than the existing empty
        // _currentTransaction, which the later agent ExecuteInTransaction reuses.
        using (EditSession gesture = session.History.BeginEdit("Earlier user gesture"))
        {
            using (gesture.Enter())
                element.Length.Value = MediaTime.FromSeconds(3);
            gesture.Complete();
        }

        using (HistoryOriginScope.Enter(agent))
            edits.ApplyEdit(patch: StartPatch(element, MediaTime.FromSeconds(4)), schemaVersion: SchemaVersion.Current);

        HistoryTransaction[] stack = session.History.GetUndoTransactionsSnapshot();
        Assert.That(
            stack[0].Id,
            Is.GreaterThan(stack[1].Id),
            "Sanity check: the earlier gesture has a higher Id than the later agent transaction."
        );

        ToolResult<HistoryStateResponse> afterAgent;
        using (HistoryOriginScope.Enter(agent))
            afterAgent = await history.ReadHistory(sinceLastSelfEdit: true);

        Assert.Multiple(() =>
        {
            Assert.That(afterAgent.IsSuccess, Is.True, afterAgent.Error?.Message);
            Assert.That(
                afterAgent.Value!.Entries,
                Is.Empty,
                "An earlier gesture must not appear as an edit made after the agent's later transaction."
            );
            Assert.That(afterAgent.Value.HasExternalEditsSinceLastSelfEdit, Is.False);
            Assert.That(afterAgent.Value.ExternalEditsSinceLastSelfEditCount, Is.Zero);
        });

        // Even after the user undoes the agent's edit and branches with a new edit,
        // the earlier gesture stays excluded by commit order while the new edit is reported.
        Assert.That(session.History.Undo(), Is.True);
        element.Length.Value = MediaTime.FromSeconds(5);
        session.History.Commit("Later user replacement");

        ToolResult<HistoryStateResponse> afterBranch;
        using (HistoryOriginScope.Enter(agent))
            afterBranch = await history.ReadHistory(sinceLastSelfEdit: true);

        Assert.Multiple(() =>
        {
            Assert.That(afterBranch.IsSuccess, Is.True, afterBranch.Error?.Message);
            Assert.That(
                afterBranch.Value!.Entries!.Select(entry => entry.Name),
                Is.EqualTo(new[] { "Later user replacement" })
            );
            Assert.That(afterBranch.Value.ExternalEditsSinceLastSelfEditCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Read_history_since_last_self_edit_uses_latest_committed_self_boundary_even_when_an_older_self_edit_survives()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid());
        (AgentToolkitTestSession session, EditTools edits, HistoryTools history) = CreateTools(scene);
        using AgentToolkitTestSession ownedSession = session;

        // A1 -> U2 -> A3 -> undo A3 -> U4. A1 survives on the undo stack, but U2 predates A3.
        using (HistoryOriginScope.Enter(agent))
            edits.ApplyEdit(patch: StartPatch(element, MediaTime.FromSeconds(2)), schemaVersion: SchemaVersion.Current);
        element.Length.Value = MediaTime.FromSeconds(3);
        session.History.Commit("U2 before A3");
        using (HistoryOriginScope.Enter(agent))
            edits.ApplyEdit(patch: StartPatch(element, MediaTime.FromSeconds(4)), schemaVersion: SchemaVersion.Current);
        Assert.That(session.History.Undo(), Is.True);
        element.Length.Value = MediaTime.FromSeconds(5);
        session.History.Commit("U4 after A3");

        ToolResult<HistoryStateResponse> state;
        using (HistoryOriginScope.Enter(agent))
            state = await history.ReadHistory(sinceLastSelfEdit: true);

        Assert.Multiple(() =>
        {
            Assert.That(state.IsSuccess, Is.True, state.Error?.Message);
            Assert.That(state.Value!.HasSelfEditInHistory, Is.True);
            Assert.That(
                state.Value.Entries!.Select(entry => entry.Name),
                Is.EqualTo(new[] { "U4 after A3" }),
                "U2 predated A3 and must not reappear as a new edit."
            );
            Assert.That(state.Value.ExternalEditsSinceLastSelfEditCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Read_history_since_last_self_edit_includes_pending_edits_in_an_open_user_session()
    {
        Scene scene = CreateSceneWithElement(out Element element);
        element.Name.Value = "Title";
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid());
        (AgentToolkitTestSession session, EditTools edits, HistoryTools history) = CreateTools(scene);
        using AgentToolkitTestSession ownedSession = session;

        using (HistoryOriginScope.Enter(agent))
            edits.ApplyEdit(patch: StartPatch(element, MediaTime.FromSeconds(2)), schemaVersion: SchemaVersion.Current);

        using EditSession gesture = session.History.BeginEdit("Open user drag");
        using (gesture.Enter())
            element.Length.Value = MediaTime.FromSeconds(6);

        ToolResult<HistoryStateResponse> state;
        using (HistoryOriginScope.Enter(agent))
            state = await history.ReadHistory(sinceLastSelfEdit: true);

        Assert.Multiple(() =>
        {
            Assert.That(state.IsSuccess, Is.True, state.Error?.Message);
            Assert.That(state.Value!.HasExternalEditsSinceLastSelfEdit, Is.True);
            Assert.That(state.Value.ExternalEditsSinceLastSelfEditCount, Is.EqualTo(1));
            Assert.That(state.Value.Entries, Has.Count.EqualTo(1));
            Assert.That(state.Value.Entries![0].Origin?.Kind, Is.EqualTo("user"));
            Assert.That(
                state.Value.Entries[0].Changes,
                Has.Some.Matches<HistoryChangeSummary>(change => change?.Property == nameof(Element.Length))
            );
            Assert.That(
                session.History.IsEditing,
                Is.True,
                "Reading history must not close the user's open edit session."
            );
        });
    }

    private static (AgentToolkitTestSession Session, EditTools Edits, HistoryTools History) CreateTools(Scene scene)
    {
        var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        return (session, new EditTools(manager), new HistoryTools(manager));
    }

    private static JsonObject StartPatch(Element element, MediaTime start)
    {
        return new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                    [nameof(Element.Start)] = start.ToTimeSpan().ToString("c"),
                }
            ),
        };
    }

    private static Scene CreateSceneWithElement(out Element element)
    {
        string dir = TestWorkspace.CreateDirectory();
        var scene = new Scene(1920, 1080, "Scene") { Uri = new Uri(Path.Combine(dir, "Scene.scene")) };
        element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(1) },
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(dir, "element.belm")),
        };
        scene.Children.Add(element);
        return scene;
    }

    private static AgentSessionManager CreateLiveManager(ILiveSessionBinding binding) =>
        TestSessions.CreateManager(LiveEditingSession.Create(binding, TestFonts.Manager));

    private sealed class PlaybackSensitiveLiveBinding(Scene scene, HistoryManager history) : ILiveSessionBinding
    {
        public bool IsPlaying { get; set; }

        public Task? PlaybackDrain { get; init; }

        public int PauseCount { get; private set; }

        public int GuardedInvocationCount { get; private set; }

        public bool HistoryMutatedWhilePlaying { get; private set; }

        public bool PendingWorkFlushedWhilePlaying { get; private set; }

        public Scene? ActiveScene => scene;

        public HistoryManager? ActiveHistory => history;

        public bool IsAlive => true;

        public void Invoke(Action action)
        {
            int undoCount = history.UndoCount;
            int redoCount = history.RedoCount;
            action();
            if (IsPlaying && (history.UndoCount != undoCount || history.RedoCount != redoCount))
            {
                HistoryMutatedWhilePlaying = true;
            }
        }

        public async ValueTask<TResult> ExecuteHistoryMutationAsync<TResult>(
            Func<HistoryManager, bool> shouldPause,
            Func<HistoryManager, TResult> operation,
            CancellationToken cancellationToken = default,
            TimeSpan? sessionWait = null
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            GuardedInvocationCount++;
            if (shouldPause(history))
            {
                PauseCount++;
                IsPlaying = false;
                if (PlaybackDrain is { } drain)
                    await drain.WaitAsync(cancellationToken);
            }

            PendingWorkFlushedWhilePlaying |= IsPlaying && history.HasPendingOperations;
            history.FlushPendingMutations();
            int undoCount = history.UndoCount;
            int redoCount = history.RedoCount;
            TResult result = operation(history);
            if (IsPlaying && (history.UndoCount != undoCount || history.RedoCount != redoCount))
            {
                HistoryMutatedWhilePlaying = true;
            }

            return result;
        }
    }
}
