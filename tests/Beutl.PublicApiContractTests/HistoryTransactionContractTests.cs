using System.Collections.Specialized;
using System.Reactive.Linq;
using Beutl.Editor;
using Beutl.Editor.Operations;

namespace Beutl.PublicApiContractTests;

public sealed class HistoryTransactionContractTests
{
    [Test]
    public void Entries_can_be_subscribed_through_the_collection_interface()
    {
        using var manager = new HistoryManager(new OperationSequenceGenerator());
        var actions = new List<NotifyCollectionChangedAction>();
        ((INotifyCollectionChanged)manager.Entries).CollectionChanged += (_, args) => actions.Add(args.Action);

        manager.Record(() => { }, () => { });
        manager.Commit("Recorded");

        Assert.That(actions, Does.Contain(NotifyCollectionChangedAction.Add));
    }

    [Test]
    public void ExecuteInTransaction_AnInnerCallJoinsTheOuterTransaction()
    {
        using var manager = new HistoryManager(new OperationSequenceGenerator());
        int value = 0;
        int flushes = 0;
        using IDisposable subscription = manager.BeforeMutation.Subscribe(_ => flushes++);

        manager.ExecuteInTransaction(
            () =>
            {
                value = 1;
                manager.Record(() => value = 1, () => value = 0);
                manager.ExecuteInTransaction(
                    () =>
                    {
                        value = 2;
                        manager.Record(() => value = 2, () => value = 1);
                    },
                    "Inner"
                );
            },
            "Outer"
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager.UndoCount, Is.EqualTo(1));
            Assert.That(manager.PeekUndo()!.DisplayName, Is.EqualTo("Outer"));
            Assert.That(flushes, Is.EqualTo(1));
        }

        manager.Undo();
        Assert.That(value, Is.Zero);
    }

    [Test]
    public void ExecuteInTransaction_AnExceptionFromAnInnerCallRollsBackTheOuterTransaction()
    {
        using var manager = new HistoryManager(new OperationSequenceGenerator());
        int value = 0;

        Assert.Throws<InvalidDataException>(() =>
            manager.ExecuteInTransaction(
                () =>
                {
                    value = 1;
                    manager.Record(() => value = 1, () => value = 0);
                    manager.ExecuteInTransaction(
                        () =>
                        {
                            value = 2;
                            manager.Record(() => value = 2, () => value = 1);
                            throw new InvalidDataException();
                        },
                        "Inner"
                    );
                },
                "Outer"
            )
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(value, Is.Zero);
            Assert.That(manager.UndoCount, Is.Zero);
            Assert.That(manager.HasPendingOperations, Is.False);
        }
    }

    [Test]
    public void ExecuteInTransaction_FromAnEntrySubscriberDuringItIsStillRefused()
    {
        using var manager = new HistoryManager(new OperationSequenceGenerator());
        Exception? refused = null;
        ((INotifyCollectionChanged)manager.Entries).CollectionChanged += (_, _) =>
        {
            try
            {
                manager.ExecuteInTransaction(() => { }, "From a subscriber");
            }
            catch (InvalidOperationException ex)
            {
                refused = ex;
            }
        };

        manager.ExecuteInTransaction(() => manager.Record(() => { }, () => { }), "Outer");

        Assert.That(refused, Is.Not.Null);
    }

    [Test]
    public void ExecuteInTransaction_CancellationDuringFlushLeavesPendingWorkUncommitted()
    {
        using var manager = new HistoryManager(new OperationSequenceGenerator());
        int value = 1;
        manager.Record(() => value = 1, () => value = 0);
        using var cancellation = new CancellationTokenSource();
        using IDisposable subscription = manager.BeforeMutation.Subscribe(_ => cancellation.Cancel());
        bool actionInvoked = false;

        Assert.Throws<OperationCanceledException>(() =>
            manager.ExecuteInTransaction(() => actionInvoked = true, "Cancelled", cancellationToken: cancellation.Token)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actionInvoked, Is.False);
            Assert.That(value, Is.EqualTo(1));
            Assert.That(manager.UndoCount, Is.Zero);
            Assert.That(manager.HasPendingOperations, Is.True);
        }
    }
}
