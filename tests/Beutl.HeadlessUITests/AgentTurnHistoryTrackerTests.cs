using System.Runtime.CompilerServices;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Operations;
using Beutl.ProjectSystem;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AgentTurnHistoryTrackerTests
{
    [AvaloniaTest]
    public void RevertsContiguousAgentCommitsAndPreservesAnEarlierPendingUserEdit()
    {
        using var history = new HistoryManager(new OperationSequenceGenerator());
        var tracker = new AgentTurnHistoryTracker();
        var turn = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), history)!;
        int value = 0;
        Record(history, () => value, next => value = next, 1);
        turn.TrackEdit(history, () =>
            history.ExecuteInTransaction(() => Record(history, () => value, next => value = next, 2), "Move title")
        );
        turn.TrackEdit(history, () =>
            history.ExecuteInTransaction(() => Record(history, () => value, next => value = next, 3), "Shorten fade")
        );

        Assert.That(tracker.Finish(turn).Single().Count, Is.EqualTo(2));
        Assert.That(turn.Changes, Is.EqualTo(new[] { "Move title", "Shorten fade" }));
        Assert.That(tracker.CanRevert(history, turn.Id), Is.True);
        Assert.That(tracker.Revert(history, turn.Id), Is.EqualTo(AgentTurnRevertResult.Reverted));
        Assert.Multiple(() =>
        {
            Assert.That(value, Is.EqualTo(1));
            Assert.That(history.UndoCount, Is.EqualTo(1));
            Assert.That(history.RedoCount, Is.EqualTo(2));
            Assert.That(tracker.CanRevert(history, turn.Id), Is.False);
        });
    }

    [AvaloniaTest]
    public void RejectsARevertIfUserAndAgentCommitsAreInterleaved()
    {
        using var history = new HistoryManager(new OperationSequenceGenerator());
        var tracker = new AgentTurnHistoryTracker();
        var turn = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), history)!;
        int value = 0;
        void SetValue(int next) => Record(history, () => value, result => value = result, next);
        turn.TrackEdit(history, () => history.ExecuteInTransaction(() => SetValue(1)));
        history.ExecuteInTransaction(() => SetValue(2));
        turn.TrackEdit(history, () => history.ExecuteInTransaction(() => SetValue(3)));

        Assert.That(tracker.Finish(turn).Single().Count, Is.EqualTo(2));
        Assert.That(tracker.CanRevert(history, turn.Id), Is.False);
        Assert.That(tracker.Revert(history, turn.Id), Is.EqualTo(AgentTurnRevertResult.HistoryChanged));
        Assert.That(value, Is.EqualTo(3));
        Assert.That(history.UndoCount, Is.EqualTo(3));
    }

    [AvaloniaTest]
    public void RechecksTheUndoStackAfterFlushingADebouncedUserEdit()
    {
        using var history = new HistoryManager(new OperationSequenceGenerator());
        var tracker = new AgentTurnHistoryTracker();
        var turn = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), history)!;
        int value = 0;
        turn.TrackEdit(history, () =>
            history.ExecuteInTransaction(() => Record(history, () => value, next => value = next, 1))
        );
        tracker.Finish(turn);
        Assert.That(tracker.CanRevert(history, turn.Id), Is.True);

        using var flush = history.BeforeMutation.Subscribe(_ =>
        {
            Record(history, () => value, next => value = next, 2);
            history.Commit("User edit");
        });
        Assert.That(tracker.Revert(history, turn.Id), Is.EqualTo(AgentTurnRevertResult.HistoryChanged));
        Assert.That(value, Is.EqualTo(2));
        Assert.That(history.UndoCount, Is.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task ARequestOnlyTracksItsThreadButEveryHistoryItEdits()
    {
        using var history = new HistoryManager(new OperationSequenceGenerator());
        using var other = new HistoryManager(new OperationSequenceGenerator());
        var tracker = new AgentTurnHistoryTracker();
        var turn = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), history)!;
        int value = 0;
        await tracker.RunRequestAsync(Guid.NewGuid(), () =>
        {
            Assert.That(AgentTurnHistoryTracker.RequestTurn, Is.Null);
            return Task.CompletedTask;
        });
        await tracker.RunRequestAsync(turn.ThreadId, async () =>
        {
            await Task.Yield();
            var routed = AgentTurnHistoryTracker.RequestTurn;
            Assert.That(routed, Is.SameAs(turn));
            routed!.TrackEdit(
                other,
                () => other.ExecuteInTransaction(() => Record(other, () => value, next => value = next, 1)),
                Named("End card")
            );
        });
        Assert.That(AgentTurnHistoryTracker.RequestTurn, Is.Null);
        Assert.That(tracker.Finish(turn), Is.EqualTo(new[] { (other, "End card", 1) }));
        Assert.That(tracker.HistoriesToRevert(turn.Id), Is.EqualTo(new[] { (other, "End card") }));
        Assert.That(tracker.Revert(history, turn.Id), Is.EqualTo(AgentTurnRevertResult.Unavailable));
        Assert.That(tracker.Revert(other, turn.Id), Is.EqualTo(AgentTurnRevertResult.Reverted));
        Assert.That(value, Is.Zero);
        Assert.That(tracker.HistoriesToRevert(turn.Id), Is.Empty);
    }

    [AvaloniaTest]
    public void RevertsEachHistoryOnItsOwnWhenTheUserEditedOneOfThem()
    {
        using var opening = new HistoryManager(new OperationSequenceGenerator());
        using var endCard = new HistoryManager(new OperationSequenceGenerator());
        var tracker = new AgentTurnHistoryTracker();
        var turn = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), opening)!;
        int first = 0;
        int second = 0;
        turn.TrackEdit(
            opening,
            () =>
                opening.ExecuteInTransaction(() => Record(opening, () => first, next => first = next, 1), "Move title"),
            Named("Opening")
        );
        turn.TrackEdit(
            endCard,
            () =>
                endCard.ExecuteInTransaction(() => Record(endCard, () => second, next => second = next, 1), "Fade out"),
            Named("End card")
        );
        turn.TrackEdit(
            opening,
            () =>
                opening.ExecuteInTransaction(
                    () => Record(opening, () => first, next => first = next, 2),
                    "Shorten fade"
                ),
            Named("Opening")
        );
        Assert.That(tracker.Finish(turn), Is.EqualTo(new[] { (opening, "Opening", 2), (endCard, "End card", 1) }));
        Assert.That(turn.Changes, Is.EqualTo(new[] { "Move title", "Fade out", "Shorten fade" }));

        endCard.ExecuteInTransaction(() => Record(endCard, () => second, next => second = next, 2));
        Assert.That(tracker.CanRevert(opening, turn.Id), Is.True);
        Assert.That(tracker.CanRevert(endCard, turn.Id), Is.False);
        Assert.That(tracker.Revert(opening, turn.Id), Is.EqualTo(AgentTurnRevertResult.Reverted));
        Assert.That(tracker.Revert(endCard, turn.Id), Is.EqualTo(AgentTurnRevertResult.HistoryChanged));
        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Zero);
            Assert.That(second, Is.EqualTo(2));
            Assert.That(tracker.HistoriesToRevert(turn.Id), Is.EqualTo(new[] { (endCard, "End card") }));
        });
    }

    [AvaloniaTest]
    public void KeepsTheSceneOfAHistoryCollectedAfterItsEditorClosedAndReportsItsChanges()
    {
        using var opening = new HistoryManager(new OperationSequenceGenerator());
        var tracker = new AgentTurnHistoryTracker();
        int changes = 0;
        tracker.HistoryChanged += (_, _) => changes++;
        Guid turnId = FinishATurnThatAlsoEditedAClosedScene(tracker, opening, out var endCard);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.That(endCard.TryGetTarget(out _), Is.False);
        Assert.That(
            tracker.HistoriesToRevert(turnId),
            Is.EqualTo(new (HistoryManager?, string)[] { (opening, "Opening"), (null, "End card") })
        );
        changes = 0;
        Assert.That(tracker.Revert(opening, turnId), Is.EqualTo(AgentTurnRevertResult.Reverted));
        Assert.Multiple(() =>
        {
            Assert.That(changes, Is.Positive);
            Assert.That(
                tracker.HistoriesToRevert(turnId),
                Is.EqualTo(new (HistoryManager?, string)[] { (null, "End card") })
            );
        });
    }

    [AvaloniaTest]
    public async Task ATurnRecordsHistoryMutationsAndFollowsTheAgentsOwnUndo()
    {
        try
        {
            (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("agent-turn-history-mutations");
            var binding = new EditViewModelLiveBinding(editor);
            HistoryManager history = editor.HistoryManager;
            var tracker = new AgentTurnHistoryTracker();
            var turn = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), history)!;
            int value = 0;
            void Edit(int next, string name) =>
                history.ExecuteInTransaction(() => Record(history, () => value, set => value = set, next), name);

            await tracker.RunRequestAsync(turn.ThreadId, async () =>
            {
                // A timeline tool commits through the history mutation path, not through InvokeEdit.
                await binding.ExecuteHistoryMutationAsync(
                    static _ => false,
                    _ =>
                    {
                        Edit(1, "Split clip");
                        return true;
                    }
                );
                binding.InvokeEdit(() => Edit(2, "Recolor"), TimeSpan.FromSeconds(5), CancellationToken.None);
                await binding.ExecuteHistoryMutationAsync(static _ => false, manager => manager.Undo());
                binding.InvokeEdit(() => Edit(3, "Recolor again"), TimeSpan.FromSeconds(5), CancellationToken.None);
            });

            Assert.That(tracker.Finish(turn).Single(), Is.EqualTo((history, editor.Scene.Name.Value, 2)));
            Assert.That(turn.Changes, Is.EqualTo(new[] { "Split clip", "Recolor again" }));
            Assert.That(tracker.Revert(history, turn.Id), Is.EqualTo(AgentTurnRevertResult.Reverted));
            Assert.That(value, Is.Zero);
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // Its own frame keeps the end card's history off the test's stack, so the collector can take it once it is closed.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Guid FinishATurnThatAlsoEditedAClosedScene(
        AgentTurnHistoryTracker tracker,
        HistoryManager opening,
        out WeakReference<HistoryManager> closed
    )
    {
        var endCard = new HistoryManager(new OperationSequenceGenerator());
        var turn = tracker.TryBegin(Guid.NewGuid(), Guid.NewGuid(), opening)!;
        EditOnce(turn, opening, "Opening");
        EditOnce(turn, endCard, "End card");
        tracker.Finish(turn);
        endCard.Dispose();
        closed = new WeakReference<HistoryManager>(endCard);
        return turn.Id;
    }

    private static void EditOnce(AgentTurnHistoryTracker.Turn turn, HistoryManager history, string scene)
    {
        int value = 0;
        turn.TrackEdit(
            history,
            () => history.ExecuteInTransaction(() => Record(history, () => value, next => value = next, 1)),
            Named(scene)
        );
    }

    private static Scene Named(string name) => new(640, 360, name);

    private static void Record(HistoryManager history, Func<int> get, Action<int> set, int value)
    {
        int before = get();
        set(value);
        history.Record(() => set(value), () => set(before));
    }
}
