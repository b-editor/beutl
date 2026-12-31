using Beutl.Editor;

namespace Beutl.UnitTests.Editor;

public sealed class HistoryOriginTests
{
    private static readonly Guid s_threadId = Guid.NewGuid();
    private readonly OperationSequenceGenerator _sequenceGenerator = new();

    [Test]
    public void Committed_and_pending_edits_default_to_the_user()
    {
        using var manager = new HistoryManager(_sequenceGenerator);

        manager.Record(() => { }, () => { });
        manager.Commit("A manual edit");
        manager.Record(() => { }, () => { });
        manager.Commit();

        HistoryTransaction[] transactions = manager.GetUndoTransactionsSnapshot();
        Assert.Multiple(() =>
        {
            Assert.That(transactions, Has.Length.EqualTo(2));
            Assert.That(transactions.Select(transaction => transaction.Origin), Is.All.EqualTo(HistoryOrigin.User));
            Assert.That(transactions.All(transaction => transaction.Timestamp != default(DateTimeOffset)), Is.True);
        });
    }

    [Test]
    public void ExecuteInTransaction_commits_pending_user_edits_before_the_agent_transaction()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        int value = 0;
        manager.Record(() => value = 2, () => value = 0);
        value = 1;
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid(), Guid.NewGuid());

        using (HistoryOriginScope.Enter(agent))
        {
            manager.ExecuteInTransaction(() =>
            {
                value = 2;
                manager.Record(() => value = 2, () => value = 1);
            }, "Agent edit");
        }

        HistoryTransaction[] transactions = manager.GetUndoTransactionsSnapshot();
        Assert.Multiple(() =>
        {
            Assert.That(value, Is.EqualTo(2));
            Assert.That(transactions, Has.Length.EqualTo(2));
            Assert.That(transactions[0].Origin, Is.EqualTo(HistoryOrigin.User), "A pending user edit must not become the agent's.");
            Assert.That(transactions[1].Origin, Is.EqualTo(agent));
        });
    }

    [Test]
    public void Before_mutation_commits_a_debounced_user_edit_as_the_user_while_an_agent_mutates()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid(), Guid.NewGuid());
        using IDisposable subscription = manager.BeforeMutation.Subscribe(_ =>
        {
            manager.Record(() => { }, () => { });
            manager.Commit("User debounce");
        });

        using (HistoryOriginScope.Enter(agent))
            manager.ExecuteInTransaction(() => manager.Record(() => { }, () => { }), "Agent edit");

        HistoryTransaction[] transactions = manager.GetUndoTransactionsSnapshot();
        Assert.Multiple(() =>
        {
            Assert.That(transactions, Has.Length.EqualTo(2));
            Assert.That(transactions[0].Origin, Is.EqualTo(HistoryOrigin.User),
                "A flushed debounce belongs to the user, not to the agent that flushed it.");
            Assert.That(transactions[0].DisplayName, Is.EqualTo("User debounce"));
            Assert.That(transactions[1].Origin, Is.EqualTo(agent));
            Assert.That(transactions[1].DisplayName, Is.EqualTo("Agent edit"));
        });
    }

    [Test]
    public void Record_with_a_different_origin_splits_the_pending_transaction()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid());

        manager.Record(() => { }, () => { });
        using (HistoryOriginScope.Enter(agent))
            manager.Record(() => { }, () => { });
        manager.Commit("Agent edit");

        HistoryTransaction[] transactions = manager.GetUndoTransactionsSnapshot();
        Assert.Multiple(() =>
        {
            Assert.That(transactions, Has.Length.EqualTo(2));
            Assert.That(transactions[0].Origin, Is.EqualTo(HistoryOrigin.User));
            Assert.That(transactions[1].Origin, Is.EqualTo(agent));
        });
    }

    [Test]
    public void A_different_origin_completes_a_yielding_session_before_committing_pending_edits()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid());

        using EditSession session = manager.BeginYieldingEdit("Timeline drag");
        using (session.Enter())
            manager.Record(() => { }, () => { });
        manager.Record(() => { }, () => { });
        using (HistoryOriginScope.Enter(agent))
            manager.Record(() => { }, () => { });
        manager.Commit("Agent edit");

        HistoryTransaction[] transactions = manager.GetUndoTransactionsSnapshot();
        Assert.Multiple(() =>
        {
            Assert.That(transactions, Has.Length.EqualTo(3));
            Assert.That(transactions[0].DisplayName, Is.EqualTo("Timeline drag"),
                "The yielding session's older edit must stay below the pending one.");
            Assert.That(transactions[0].Origin, Is.EqualTo(HistoryOrigin.User));
            Assert.That(transactions[1].Origin, Is.EqualTo(HistoryOrigin.User));
            Assert.That(transactions[2].DisplayName, Is.EqualTo("Agent edit"));
            Assert.That(transactions[2].Origin, Is.EqualTo(agent));
        });
    }

    [Test]
    public void BeginEdit_stamps_the_session_with_the_ambient_origin()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid(), Guid.NewGuid());

        using (HistoryOriginScope.Enter(agent))
        {
            EditSession session = manager.BeginEdit("Agent gesture");
            using (session.Enter())
                manager.Record(() => { }, () => { });
            session.Complete();
        }

        HistoryTransaction[] transactions = manager.GetUndoTransactionsSnapshot();
        Assert.Multiple(() =>
        {
            Assert.That(transactions, Has.Length.EqualTo(1));
            Assert.That(transactions[0].Origin, Is.EqualTo(agent));
            Assert.That(transactions[0].Timestamp, Is.Not.EqualTo(default(DateTimeOffset)));
        });
    }

    [Test]
    public void Undo_and_redo_preserve_the_origin_and_timestamp()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid(), Guid.NewGuid());
        using (HistoryOriginScope.Enter(agent))
            manager.ExecuteInTransaction(() => manager.Record(() => { }, () => { }), "Agent edit");
        DateTimeOffset committedAt = manager.GetUndoTransactionsSnapshot().Single().Timestamp;

        Assert.That(manager.Undo(), Is.True);
        HistoryTransaction undone = manager.GetRedoTransactionsSnapshot().Single();
        Assert.That(manager.Redo(), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(undone.Origin, Is.EqualTo(agent));
            Assert.That(undone.Timestamp, Is.EqualTo(committedAt));
            Assert.That(manager.GetUndoTransactionsSnapshot().Single().Origin, Is.EqualTo(agent));
            Assert.That(manager.GetUndoTransactionsSnapshot().Single().Timestamp, Is.EqualTo(committedAt));
        });
    }

    [Test]
    public void Snapshots_return_undo_oldest_first_and_redo_next_to_redo_first()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        long[] commits =
        [
            Commit(manager, "First"),
            Commit(manager, "Second"),
            Commit(manager, "Third")
        ];

        Assert.That(manager.GetUndoTransactionsSnapshot().Select(transaction => transaction.Id),
            Is.EqualTo(commits));

        Assert.That(manager.Undo(), Is.True);
        Assert.That(manager.Undo(), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(manager.GetUndoTransactionsSnapshot().Select(transaction => transaction.Id),
                Is.EqualTo(new[] { commits[0] }));
            Assert.That(manager.GetRedoTransactionsSnapshot().Select(transaction => transaction.Id),
                Is.EqualTo(new[] { commits[1], commits[2] }));
        });
    }

    [TestCase(HistoryOriginKind.User, HistoryOriginKind.User, true)]
    [TestCase(HistoryOriginKind.AgentTurn, HistoryOriginKind.AgentTurn, true)]
    [TestCase(HistoryOriginKind.ExternalMcp, HistoryOriginKind.ExternalMcp, true)]
    [TestCase(HistoryOriginKind.FileSession, HistoryOriginKind.FileSession, true)]
    [TestCase(HistoryOriginKind.User, HistoryOriginKind.AgentTurn, false)]
    [TestCase(HistoryOriginKind.AgentTurn, HistoryOriginKind.ExternalMcp, false)]
    [TestCase(HistoryOriginKind.ExternalMcp, HistoryOriginKind.FileSession, false)]
    [TestCase(HistoryOriginKind.FileSession, HistoryOriginKind.User, false)]
    public void Same_kind_actors_keep_their_identity(HistoryOriginKind first, HistoryOriginKind second, bool expected)
    {
        Assert.That(Create(first).IsSameActor(Create(second)), Is.EqualTo(expected));
    }

    [Test]
    public void Agent_turns_of_one_thread_are_the_same_actor_across_turns()
    {
        var threadId = Guid.NewGuid();
        var firstTurn = HistoryOrigin.ForAgentTurn(threadId, Guid.NewGuid());
        var secondTurn = HistoryOrigin.ForAgentTurn(threadId, Guid.NewGuid());

        Assert.Multiple(() =>
        {
            Assert.That(firstTurn.IsSameActor(secondTurn), Is.True);
            Assert.That(firstTurn.IsSameActor(HistoryOrigin.ForAgentTurn(Guid.NewGuid())), Is.False);
            Assert.That(HistoryOrigin.ForAgentTurn(threadId).IsSameActor(null), Is.False);
        });
    }

    [Test]
    public void External_mcp_actors_match_by_client_id_then_name_then_anonymity()
    {
        var client = HistoryOrigin.ForExternalMcp("client-1", "Claude");
        Assert.Multiple(() =>
        {
            Assert.That(client.IsSameActor(HistoryOrigin.ForExternalMcp("client-1", "Other name")), Is.True);
            Assert.That(client.IsSameActor(HistoryOrigin.ForExternalMcp("client-2")), Is.False);
            // A client that identifies itself by id never matches one that only shares its display name.
            Assert.That(HistoryOrigin.ForExternalMcp(clientName: "Claude")
                .IsSameActor(HistoryOrigin.ForExternalMcp("client-x", "Claude")), Is.False);
            Assert.That(HistoryOrigin.ForExternalMcp("client-x", "Claude")
                .IsSameActor(HistoryOrigin.ForExternalMcp(clientName: "Claude")), Is.False);
            // Clients without an ID fall back to the shared display name when both name themselves.
            Assert.That(HistoryOrigin.ForExternalMcp(clientName: "Claude")
                .IsSameActor(HistoryOrigin.ForExternalMcp(clientName: "Claude")), Is.True);
            Assert.That(HistoryOrigin.ForExternalMcp(clientName: "Claude")
                .IsSameActor(HistoryOrigin.ForExternalMcp(clientName: "Other")), Is.False);
            // Anonymous direct HTTP clients are one actor.
            Assert.That(HistoryOrigin.ForExternalMcp().IsSameActor(HistoryOrigin.ForExternalMcp("", "")), Is.True);
            Assert.That(HistoryOrigin.ForExternalMcp().IsSameActor(client), Is.False);
        });
    }

    [Test]
    public void File_sessions_match_by_session_id_and_client()
    {
        Assert.Multiple(() =>
        {
            Assert.That(HistoryOrigin.ForFileSession("a").IsSameActor(HistoryOrigin.ForFileSession("a")), Is.True);
            Assert.That(HistoryOrigin.ForFileSession("a").IsSameActor(HistoryOrigin.ForFileSession("a", "client", "Client")), Is.False,
                "A client that identifies itself is not the anonymous session actor.");
            Assert.That(HistoryOrigin.ForFileSession("a", "client", "Client")
                .IsSameActor(HistoryOrigin.ForFileSession("a", "client", "Client")), Is.True);
            Assert.That(HistoryOrigin.ForFileSession("a", "client-1")
                .IsSameActor(HistoryOrigin.ForFileSession("a", "client-2")), Is.False,
                "Two MCP clients sharing a file session are distinct actors.");
            Assert.That(HistoryOrigin.ForFileSession("a").IsSameActor(HistoryOrigin.ForFileSession("b")), Is.False);
        });
    }

    [Test]
    public void Recording_from_another_origin_inside_an_open_session_throws_and_keeps_the_session_intact()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        using EditSession session = manager.BeginEdit("User drag");
        using (session.Enter())
            manager.Record(() => { }, () => { });

        Assert.Multiple(() =>
        {
            Assert.That(() =>
            {
                using (session.Enter())
                using (HistoryOriginScope.Enter(HistoryOrigin.ForAgentTurn(Guid.NewGuid())))
                    manager.Record(() => { }, () => { });
            }, Throws.InvalidOperationException);
            Assert.That(session.Transaction.Origin, Is.EqualTo(HistoryOrigin.User));
            Assert.That(session.Transaction.OperationCount, Is.EqualTo(1),
                "The rejected write must not join the gesture's transaction.");
            Assert.That(manager.IsEditing, Is.True);
        });
    }

    // RunAfterEditAsync records an edit with the origin of whoever handed it over, whether it ran at once or waited,
    // and whoever ended the session that it waited for (#6670).
    [Test]
    public void An_edit_run_after_a_session_is_recorded_with_the_origin_of_its_caller()
    {
        // Null is the user, who works in no scope.
        HistoryOrigin?[] actors =
        [
            null,
            HistoryOrigin.ForAgentTurn(Guid.NewGuid(), Guid.NewGuid()),
            HistoryOrigin.ForExternalMcp("client", "Client"),
        ];

        Assert.Multiple(() =>
        {
            foreach (HistoryOrigin? caller in actors)
            {
                foreach (EditWrite write in Enum.GetValues<EditWrite>())
                {
                    AssertEditRunAtOnce(caller, write);
                    foreach (HistoryOrigin? drainer in actors)
                    {
                        foreach (SessionEnding ending in Enum.GetValues<SessionEnding>())
                            AssertQueuedEdit(caller, write, drainer, ending);
                    }
                }
            }
        });
    }

    [Test]
    public void A_queued_edit_that_throws_leaves_its_origin_neither_to_the_next_edit_nor_to_the_caller()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid());
        var client = HistoryOrigin.ForExternalMcp("client");
        EditSession session = manager.BeginEdit("Drag");
        Task failing;
        using (HistoryOriginScope.Enter(agent))
            failing = manager.RunAfterEditAsync(() => throw new InvalidOperationException("boom"));
        Task next = manager.RunAfterEditAsync(() => Write(manager, EditWrite.Transaction));

        using (HistoryOriginScope.Enter(client))
        {
            session.Complete();
            Assert.That(HistoryOriginScope.Current, Is.EqualTo(client));
        }

        Assert.Multiple(() =>
        {
            Assert.That(failing.IsFaulted, Is.True);
            Assert.That(next.IsCompletedSuccessfully, Is.True);
            Assert.That(manager.PeekUndo()!.Origin, Is.EqualTo(HistoryOrigin.User));
        });
    }

    [Test]
    public void A_queued_edit_keeps_the_origin_of_a_scope_that_its_caller_has_left()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid(), Guid.NewGuid());
        EditSession session = manager.BeginEdit("Drag");
        Task queued;
        using (HistoryOriginScope.Enter(agent))
            queued = manager.RunAfterEditAsync(() => Write(manager, EditWrite.RecordAndCommit));
        Assert.That(HistoryOriginScope.Current, Is.Null);

        session.Complete();

        Assert.Multiple(() =>
        {
            Assert.That(queued.IsCompletedSuccessfully, Is.True);
            Assert.That(manager.PeekUndo()!.Origin, Is.EqualTo(agent));
        });
    }

    [Test]
    public void The_last_committed_transaction_boundary_survives_a_branched_undo()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid());
        Commit(manager, "User setup");
        using (HistoryOriginScope.Enter(agent))
            manager.ExecuteInTransaction(() => manager.Record(() => { }, () => { }), "Agent edit");
        long agentCommitSequence = manager.GetUndoTransactionsSnapshot()[^1].CommitSequence;

        Assert.That(manager.Undo(), Is.True);
        Commit(manager, "User replacement");

        Assert.Multiple(() =>
        {
            Assert.That(manager.GetUndoTransactionsSnapshot().Select(transaction => transaction.Origin),
                Is.EqualTo(new[] { HistoryOrigin.User, HistoryOrigin.User }));
            Assert.That(manager.GetLastCommittedSequence(agent), Is.EqualTo(agentCommitSequence),
                "The boundary remains after the agent's transaction leaves the undo stack.");
            Assert.That(manager.GetLastCommittedSequence(HistoryOrigin.ForAgentTurn(Guid.NewGuid())), Is.Null);
        });
    }

    [Test]
    public void CaptureOutsideEditsSnapshot_reports_a_surviving_self_edit_and_the_edits_after_it()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid());
        Commit(manager, "User setup");
        using (HistoryOriginScope.Enter(agent))
            manager.ExecuteInTransaction(() => manager.Record(() => { }, () => { }), "Agent edit");
        long agentSequence = manager.GetUndoTransactionsSnapshot()[^1].CommitSequence;
        Commit(manager, "User after");
        // Uncommitted user work already changed the scene, so the snapshot must still list it.
        manager.Record(() => { }, () => { });

        HistoryOutsideEditsSnapshot snapshot = manager.CaptureOutsideEditsSnapshot(agent);

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Undo.Select(transaction => transaction.DisplayName),
                Is.EqualTo(new[] { "User setup", "Agent edit", "User after" }));
            Assert.That(snapshot.Redo, Is.Empty);
            Assert.That(snapshot.LastSelfUndoIndex, Is.EqualTo(1));
            Assert.That(snapshot.LastCommittedSelfSequence, Is.EqualTo(agentSequence));
            Assert.That(snapshot.UndoneSelfEditsCount, Is.Zero);
            Assert.That(snapshot.OutsideEdits.Select(edit => (edit.Transaction.DisplayName, edit.IsPending)),
                Is.EqualTo(new (string?, bool)[] { ("User after", false), (null, true) }),
                "Only edits after the caller's boundary are outside work, and pending work still counts.");
        });

        HistoryOutsideEditsSnapshot anonymous = manager.CaptureOutsideEditsSnapshot(null);
        Assert.Multiple(() =>
        {
            Assert.That(anonymous.LastSelfUndoIndex, Is.EqualTo(-1));
            Assert.That(anonymous.LastCommittedSelfSequence, Is.Null);
            Assert.That(anonymous.UndoneSelfEditsCount, Is.Zero);
            Assert.That(anonymous.OutsideEdits, Has.Length.EqualTo(4),
                "Without an actor every committed and pending edit is outside work.");
        });
    }

    [Test]
    public void CaptureOutsideEditsSnapshot_uses_the_commit_boundary_after_a_branched_undo()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid());
        using (HistoryOriginScope.Enter(agent))
        {
            manager.ExecuteInTransaction(() => manager.Record(() => { }, () => { }), "Agent first");
            manager.ExecuteInTransaction(() => manager.Record(() => { }, () => { }), "Agent second");
        }

        long lastAgentSequence = manager.GetUndoTransactionsSnapshot()[^1].CommitSequence;
        Assert.That(manager.Undo(), Is.True);
        manager.Record(() => { }, () => { });

        HistoryOutsideEditsSnapshot snapshot = manager.CaptureOutsideEditsSnapshot(agent);

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Undo.Select(transaction => transaction.DisplayName),
                Is.EqualTo(new[] { "Agent first" }));
            Assert.That(snapshot.Redo, Has.Length.EqualTo(1));
            Assert.That(snapshot.LastSelfUndoIndex, Is.EqualTo(0),
                "The older self-edit survives on the undo stack.");
            Assert.That(snapshot.LastCommittedSelfSequence, Is.EqualTo(lastAgentSequence),
                "The undone self-edit still holds the commit-order boundary.");
            Assert.That(snapshot.UndoneSelfEditsCount, Is.EqualTo(1));
            Assert.That(snapshot.OutsideEdits.Select(edit => (edit.IsPending, edit.Transaction.Origin.Kind)),
                Is.EqualTo(new[] { (true, HistoryOriginKind.User) }),
                "The pending user edit is the only edit made after the caller's last commit.");
        });
    }

    [Test]
    public void Record_auto_split_stages_the_incoming_operation_before_publishing_the_previous_entry()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid());
        int value = 0;

        // Pending user edit: 0 -> 1.
        value = 1;
        manager.Record(() => value = 1, () => value = 0);

        bool observerRan = false;
        var (subscription, _, _) = manager.SubscribeEntries((_, args) =>
        {
            if (observerRan || args.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add)
                return;
            observerRan = true;
            // Synchronous observer mutates 2 -> 3 while the previous user entry is being published.
            value = 3;
            manager.Record(() => value = 3, () => value = 2);
        });

        using (subscription)
        using (HistoryOriginScope.Enter(agent))
        {
            value = 2;
            manager.Record(() => value = 2, () => value = 1);
        }

        manager.Commit("Agent + observer");
        Assert.That(observerRan, Is.True);
        Assert.That(value, Is.EqualTo(3));

        // Undoing the agent transaction must revert 2->3 first, then 1->2, leaving 1.
        Assert.That(manager.Undo(), Is.True);
        Assert.That(value, Is.EqualTo(1));

        // Redoing must replay 1->2 first, then 2->3, restoring 3.
        Assert.That(manager.Redo(), Is.True);
        Assert.That(value, Is.EqualTo(3));

        HistoryTransaction[] transactions = manager.GetUndoTransactionsSnapshot();
        Assert.Multiple(() =>
        {
            Assert.That(transactions, Has.Length.EqualTo(2));
            Assert.That(transactions[0].Origin, Is.EqualTo(HistoryOrigin.User));
            Assert.That(transactions[1].Origin, Is.EqualTo(agent));
        });
    }

    [Test]
    public void Operations_recorded_during_final_isolated_entry_publication_keep_the_current_origin()
    {
        using var manager = new HistoryManager(_sequenceGenerator);
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid());
        bool observerRan = false;
        var (subscription, _, _) = manager.SubscribeEntries((_, args) =>
        {
            if (observerRan || args.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add)
                return;
            observerRan = true;
            manager.Record(() => { }, () => { });
        });

        using (subscription)
        using (HistoryOriginScope.Enter(agent))
        {
            manager.ExecuteInTransaction(() => manager.Record(() => { }, () => { }), "Isolated agent edit");
        }

        manager.Commit("Follow-up from observer");
        HistoryTransaction[] transactions = manager.GetUndoTransactionsSnapshot();
        Assert.Multiple(() =>
        {
            Assert.That(observerRan, Is.True);
            Assert.That(transactions, Has.Length.EqualTo(2));
            Assert.That(transactions[0].Origin, Is.EqualTo(agent));
            Assert.That(transactions[1].Origin, Is.EqualTo(agent),
                "An operation recorded during final isolated publication must not fall back to User.");
        });
    }

    [Test]
    public void The_ambient_scope_restores_the_previous_origin_and_ignores_a_double_dispose()
    {
        var agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid());
        Assert.That(HistoryOriginScope.Current, Is.Null);

        IDisposable scope = HistoryOriginScope.Enter(agent);
        Assert.That(HistoryOriginScope.Current, Is.EqualTo(agent));

        using (HistoryOriginScope.Enter(HistoryOrigin.User))
            Assert.That(HistoryOriginScope.Current, Is.EqualTo(HistoryOrigin.User));

        scope.Dispose();
        scope.Dispose();
        Assert.That(HistoryOriginScope.Current, Is.Null);
    }

    private enum EditWrite
    {
        Transaction,
        RecordAndCommit,
        OwnSession
    }

    private enum SessionEnding
    {
        Complete,
        Cancel,
        Dispose,
        // A commit of edits made outside a yielding session completes it first.
        YieldingCommit,
        // A BeforeMutation listener completes the session, and the transaction that fired it empties the queue.
        ListenerFlush
    }

    private void AssertEditRunAtOnce(HistoryOrigin? caller, EditWrite write)
    {
        string combination = $"{Name(caller)} caller, {write}, run at once";
        using var manager = new HistoryManager(_sequenceGenerator);
        Task edit;
        using (HistoryOriginScope.Enter(caller))
        {
            edit = manager.RunAfterEditAsync(() => Write(manager, write));
            Assert.That(HistoryOriginScope.Current, Is.EqualTo(caller), combination);
        }

        AssertRecordedAs(manager, edit, caller, combination);
    }

    private void AssertQueuedEdit(HistoryOrigin? caller, EditWrite write, HistoryOrigin? drainer, SessionEnding ending)
    {
        string combination = $"{Name(caller)} caller, {write}, queue emptied by {Name(drainer)} through {ending}";
        using var manager = new HistoryManager(_sequenceGenerator);
        EditSession session = ending == SessionEnding.YieldingCommit
            ? manager.BeginYieldingEdit("Drag")
            : manager.BeginEdit("Drag");
        using (session.Enter())
            manager.Record(() => { }, () => { });

        Task edit;
        using (HistoryOriginScope.Enter(caller))
            edit = manager.RunAfterEditAsync(() => Write(manager, write));
        Assert.That(edit.IsCompleted, Is.False, combination);

        using (HistoryOriginScope.Enter(drainer))
        {
            Assert.That(() => End(manager, session, ending), Throws.Nothing, combination);
            Assert.That(HistoryOriginScope.Current, Is.EqualTo(drainer), combination);
        }

        AssertRecordedAs(manager, edit, caller, combination);
    }

    private static void Write(HistoryManager manager, EditWrite write)
    {
        switch (write)
        {
            case EditWrite.Transaction:
                manager.ExecuteInTransaction(() => manager.Record(() => { }, () => { }), "Edit");
                break;
            case EditWrite.RecordAndCommit:
                manager.Record(() => { }, () => { });
                manager.Commit("Edit");
                break;
            case EditWrite.OwnSession:
                using (EditSession own = manager.BeginEdit("Edit"))
                {
                    using (own.Enter())
                        manager.Record(() => { }, () => { });
                    own.Complete();
                }

                break;
        }
    }

    private static void End(HistoryManager manager, EditSession session, SessionEnding ending)
    {
        switch (ending)
        {
            case SessionEnding.Complete:
                session.Complete();
                break;
            case SessionEnding.Cancel:
                session.Cancel();
                break;
            case SessionEnding.Dispose:
                session.Dispose();
                break;
            case SessionEnding.YieldingCommit:
                manager.Record(() => { }, () => { });
                manager.Commit("Other");
                break;
            case SessionEnding.ListenerFlush:
                using (manager.BeforeMutation.Subscribe(_ =>
                       {
                           if (session.IsOpen)
                               session.Complete();
                       }))
                {
                    manager.ExecuteInTransaction(() => manager.Record(() => { }, () => { }), "Other");
                }

                break;
        }
    }

    private static void AssertRecordedAs(HistoryManager manager, Task edit, HistoryOrigin? caller, string combination)
    {
        Assert.That(edit.IsCompletedSuccessfully, Is.True, $"{combination}: {edit.Exception?.InnerException?.Message}");
        HistoryTransaction? entry = manager.GetUndoTransactionsSnapshot()
            .SingleOrDefault(transaction => transaction.DisplayName == "Edit");
        Assert.That(entry?.Origin, Is.EqualTo(caller ?? HistoryOrigin.User), combination);
    }

    private static string Name(HistoryOrigin? origin) => origin?.Kind.ToString() ?? "User";

    private static long Commit(HistoryManager manager, string name)
    {
        manager.Record(() => { }, () => { });
        manager.Commit(name);
        return manager.GetUndoTransactionsSnapshot()[^1].Id;
    }

    private static HistoryOrigin Create(HistoryOriginKind kind)
        => kind switch
        {
            HistoryOriginKind.User => HistoryOrigin.User,
            HistoryOriginKind.AgentTurn => HistoryOrigin.ForAgentTurn(s_threadId),
            HistoryOriginKind.ExternalMcp => HistoryOrigin.ForExternalMcp("shared"),
            HistoryOriginKind.FileSession => HistoryOrigin.ForFileSession("shared"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
}
