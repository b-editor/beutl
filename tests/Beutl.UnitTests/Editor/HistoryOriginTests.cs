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
            // Clients without an ID fall back to the shared display name when both name themselves.
            Assert.That(HistoryOrigin.ForExternalMcp(clientName: "Claude")
                .IsSameActor(HistoryOrigin.ForExternalMcp("client-x", "Claude")), Is.True);
            Assert.That(HistoryOrigin.ForExternalMcp(clientName: "Claude")
                .IsSameActor(HistoryOrigin.ForExternalMcp(clientName: "Other")), Is.False);
            // Anonymous direct HTTP clients are one actor.
            Assert.That(HistoryOrigin.ForExternalMcp().IsSameActor(HistoryOrigin.ForExternalMcp("", "")), Is.True);
            Assert.That(HistoryOrigin.ForExternalMcp().IsSameActor(client), Is.False);
        });
    }

    [Test]
    public void File_sessions_match_by_session_id()
    {
        Assert.Multiple(() =>
        {
            Assert.That(HistoryOrigin.ForFileSession("a").IsSameActor(HistoryOrigin.ForFileSession("a", "client", "Client")), Is.True);
            Assert.That(HistoryOrigin.ForFileSession("a").IsSameActor(HistoryOrigin.ForFileSession("b")), Is.False);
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
