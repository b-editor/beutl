using System.Collections.Concurrent;
using System.Threading.Channels;
using Beutl.RemoteControl;
using Beutl.Services;

namespace Beutl.HeadlessUITests;

// The shared per-session bookkeeping of the remote playbacks, timelines and project opener (#5576).
[TestFixture]
public sealed class RemoteSessionProjectsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Test]
    public async Task A_close_after_the_count_makes_keep_and_replace_insertions_leave()
    {
        await using var pair = await SessionPair.ConnectAsync();
        RemoteSession session = pair.Session;
        var projects = new RemoteSessionProjects<Entry>();

        long closes = projects.CloseCount(session, "p1");
        Assert.That(projects.Close(session, "p1"), Is.Null, "nothing was held");
        Assert.That(projects.CloseCount(session, "p1"), Is.EqualTo(1));

        var entry = new Entry("first");
        Assert.Multiple(() =>
        {
            Assert.That(
                projects.TryAdd(session, "p1", closes, entry, out Entry? existing),
                Is.EqualTo(RemoteSessionInsertOutcome.Left)
            );
            Assert.That(existing, Is.Null);
            Assert.That(
                projects.AddOrReplace(session, "p1", closes, entry, out Entry? replaced),
                Is.EqualTo(RemoteSessionInsertOutcome.Left)
            );
            Assert.That(replaced, Is.Null);
        });
        Assert.That(projects.Active, Is.Empty, "a request that saw a close before inserting keeps nothing");

        closes = projects.CloseCount(session, "p1");
        Assert.That(projects.TryAdd(session, "p1", closes, entry, out _), Is.EqualTo(RemoteSessionInsertOutcome.Added));
        Assert.That(projects.Active, Is.EqualTo(new[] { entry }));
    }

    [Test]
    public async Task A_close_of_the_named_or_resolved_project_after_a_snapshot_makes_join_insertions_leave()
    {
        await using var pair = await SessionPair.ConnectAsync();
        RemoteSession session = pair.Session;
        var projects = new RemoteSessionProjects<Entry>();
        var entry = new Entry("resolved");

        // An open named "alias" but resolved to "resolved": closing either after the snapshot must leave nothing.
        Dictionary<string, long> snapshot = projects.CloseCountsSnapshot(session);
        Assert.That(projects.Close(session, "alias"), Is.Null);
        Assert.That(
            projects.TryAddOrJoin(session, "resolved", "alias", snapshot, entry, _ => true, out Entry? kept),
            Is.EqualTo(RemoteSessionInsertOutcome.Left)
        );
        Assert.That(kept, Is.Null);
        Assert.That(projects.Active, Is.Empty);

        snapshot = projects.CloseCountsSnapshot(session);
        Assert.That(projects.Close(session, "resolved"), Is.Null);
        Assert.That(
            projects.TryAddOrJoin(session, "resolved", "alias", snapshot, entry, _ => true, out kept),
            Is.EqualTo(RemoteSessionInsertOutcome.Left)
        );
        Assert.That(kept, Is.Null);
        Assert.That(projects.Active, Is.Empty);

        snapshot = projects.CloseCountsSnapshot(session);
        Assert.That(
            projects.TryAddOrJoin(session, "resolved", "alias", snapshot, entry, _ => true, out kept),
            Is.EqualTo(RemoteSessionInsertOutcome.Added)
        );
        Assert.That(kept, Is.SameAs(entry));
        Assert.That(projects.Active, Is.EqualTo(new[] { entry }));
    }

    [Test]
    public async Task Keep_existing_leaves_the_winner_and_replace_existing_hands_back_the_entry_it_replaced()
    {
        await using var pair = await SessionPair.ConnectAsync();
        RemoteSession session = pair.Session;
        var projects = new RemoteSessionProjects<Entry>();
        var first = new Entry("first");
        var second = new Entry("second");
        var third = new Entry("third");

        long closes = projects.CloseCount(session, "p");
        Assert.That(
            projects.TryAdd(session, "p", closes, first, out Entry? existing),
            Is.EqualTo(RemoteSessionInsertOutcome.Added)
        );
        Assert.That(existing, Is.Null);
        Assert.That(
            projects.TryAdd(session, "p", closes, second, out existing),
            Is.EqualTo(RemoteSessionInsertOutcome.Existing)
        );
        Assert.Multiple(() =>
        {
            Assert.That(existing, Is.SameAs(first));
            Assert.That(projects.Active, Is.EqualTo(new[] { first }), "keeping leaves the entry that already won");
        });

        Assert.That(
            projects.AddOrReplace(session, "p", closes, third, out Entry? replaced),
            Is.EqualTo(RemoteSessionInsertOutcome.Added)
        );
        Assert.Multiple(() =>
        {
            Assert.That(replaced, Is.SameAs(first));
            Assert.That(projects.Active, Is.EqualTo(new[] { third }), "replacing swaps in the new entry");
        });

        // A join either adjusts the existing entry or reports a conflict without replacing it.
        Entry? joined = null;
        Assert.That(
            projects.TryAddOrJoin(
                session,
                "p",
                null,
                projects.CloseCountsSnapshot(session),
                second,
                existing => existing.Id == "other",
                out joined
            ),
            Is.EqualTo(RemoteSessionInsertOutcome.Conflict)
        );
        Assert.That(joined, Is.Null);
        Assert.That(projects.Active, Is.EqualTo(new[] { third }));

        // A replacement that lost the close race leaves the existing entry alone.
        closes = projects.CloseCount(session, "p");
        Assert.That(projects.Close(session, "p"), Is.SameAs(third));
        Assert.That(
            projects.AddOrReplace(session, "p", closes, second, out replaced),
            Is.EqualTo(RemoteSessionInsertOutcome.Left)
        );
        Assert.Multiple(() =>
        {
            Assert.That(replaced, Is.Null);
            Assert.That(projects.Active, Is.Empty);
        });
    }

    [Test]
    public async Task TryAddOrJoin_and_TryRelease_keep_shared_entries_until_last_release_and_ignore_replacements()
    {
        await using var pair = await SessionPair.ConnectAsync();
        RemoteSession session = pair.Session;
        var projects = new RemoteSessionProjects<Entry>();
        var first = new Entry("same");
        var second = new Entry("same");
        var replacement = new Entry("newer");

        Assert.That(
            projects.TryAddOrJoin(
                session,
                "p",
                null,
                projects.CloseCountsSnapshot(session),
                first,
                _ => true,
                out Entry? kept
            ),
            Is.EqualTo(RemoteSessionInsertOutcome.Added)
        );
        Assert.That(kept, Is.SameAs(first));

        Assert.That(
            projects.TryAddOrJoin(
                session,
                "p",
                null,
                projects.CloseCountsSnapshot(session),
                second,
                existing =>
                {
                    existing.OpenCount++;
                    return true;
                },
                out kept
            ),
            Is.EqualTo(RemoteSessionInsertOutcome.Existing)
        );
        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.SameAs(first));
            Assert.That(first.OpenCount, Is.EqualTo(2));
            Assert.That(projects.Active, Is.EqualTo(new[] { first }));
        });

        Assert.That(projects.TryRelease(session, "p", first, existing => --existing.OpenCount == 0), Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(first.OpenCount, Is.EqualTo(1));
            Assert.That(projects.Active, Is.EqualTo(new[] { first }));
        });

        Assert.That(projects.TryRelease(session, "p", first, existing => --existing.OpenCount == 0), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(first.OpenCount, Is.Zero);
            Assert.That(projects.Active, Is.Empty);
        });

        Assert.That(
            projects.TryAdd(session, "p", projects.CloseCount(session, "p"), replacement, out _),
            Is.EqualTo(RemoteSessionInsertOutcome.Added)
        );
        Assert.That(projects.TryRelease(session, "p", first, _ => true), Is.False);
        Assert.That(projects.Active, Is.EqualTo(new[] { replacement }));
    }

    [Test]
    public async Task Session_end_cleans_entries_and_closes_and_disposes_them_outside_the_lock()
    {
        await using var pair = await SessionPair.ConnectAsync();
        RemoteSession session = pair.Session;
        var cleaned = new ConcurrentQueue<Entry>();
        var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readDuringCleanupDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allCleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int entered = 0;
        var projects = new RemoteSessionProjects<Entry>(async entry =>
        {
            if (Interlocked.Exchange(ref entered, 1) == 0)
            {
                cleanupEntered.TrySetResult();
                await readDuringCleanupDone.Task.WaitAsync(Timeout);
            }
            cleaned.Enqueue(entry);
            if (cleaned.Count == 2)
                allCleaned.TrySetResult();
        });
        var held = new Entry("held");
        var comment = new Entry("comment");

        Assert.That(
            projects.TryAdd(session, "p", projects.CloseCount(session, "p"), held, out _),
            Is.EqualTo(RemoteSessionInsertOutcome.Added)
        );
        Assert.That(
            projects.TryAdd(session, "other", projects.CloseCount(session, "other"), comment, out _),
            Is.EqualTo(RemoteSessionInsertOutcome.Added)
        );
        projects.Track(session);

        // A close with no held entry still records the close for a request that may be in flight.
        Assert.That(projects.Close(session, "gone"), Is.Null);
        Assert.That(projects.CloseCount(session, "gone"), Is.EqualTo(1));

        Task readDuringCleanup = Task.Run(async () =>
        {
            await cleanupEntered.Task.WaitAsync(Timeout);
            _ = projects.Active;
            _ = projects.CloseCount(session, "gone");
            readDuringCleanupDone.TrySetResult();
        });

        await session.CloseAsync();
        await readDuringCleanup.WaitAsync(Timeout);
        await allCleaned.Task.WaitAsync(Timeout);

        Assert.Multiple(() =>
        {
            Assert.That(projects.Active, Is.Empty);
            Assert.That(cleaned, Is.EqualTo(new[] { held, comment }));
            Assert.That(projects.CloseCount(session, "gone"), Is.Zero, "session end clears the closes");
        });
    }

    [Test]
    public async Task Track_after_the_session_closed_cleans_what_the_session_held()
    {
        await using var pair = await SessionPair.ConnectAsync();
        RemoteSession session = pair.Session;
        var cleaned = new ConcurrentQueue<Entry>();
        var projects = new RemoteSessionProjects<Entry>(entry =>
        {
            cleaned.Enqueue(entry);
            return ValueTask.CompletedTask;
        });
        var held = new Entry("held");

        Assert.That(
            projects.TryAdd(session, "p", projects.CloseCount(session, "p"), held, out _),
            Is.EqualTo(RemoteSessionInsertOutcome.Added)
        );
        await session.CloseAsync();
        Assert.That(projects.Active, Is.EqualTo(new[] { held }), "nothing tracked the session yet");

        projects.Track(session);

        Assert.That(projects.Active, Is.Empty);
        Assert.That(cleaned, Is.EqualTo(new[] { held }));
    }

    [Test]
    public async Task RemoveWhere_returns_only_the_matching_entries_for_the_caller_to_clean_up()
    {
        await using var one = await SessionPair.ConnectAsync();
        await using var two = await SessionPair.ConnectAsync();
        var cleaned = new ConcurrentQueue<Entry>();
        var projects = new RemoteSessionProjects<Entry>(entry =>
        {
            cleaned.Enqueue(entry);
            return ValueTask.CompletedTask;
        });
        var keep = new Entry("keep");
        var remove = new Entry("remove", selected: true);
        var removeOther = new Entry("remove-other", selected: true);

        Assert.That(projects.TryAdd(one.Session, "p", 0, keep, out _), Is.EqualTo(RemoteSessionInsertOutcome.Added));
        Assert.That(projects.TryAdd(one.Session, "q", 0, remove, out _), Is.EqualTo(RemoteSessionInsertOutcome.Added));
        Assert.That(
            projects.TryAdd(two.Session, "p", 0, removeOther, out _),
            Is.EqualTo(RemoteSessionInsertOutcome.Added)
        );

        Entry[] removed = projects.RemoveWhere(entry => entry.Selected);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.EqualTo(new[] { remove, removeOther }));
            Assert.That(projects.Active, Is.EqualTo(new[] { keep }));
            Assert.That(projects.ProjectIdsOf(one.Session), Is.EqualTo(new[] { "p" }));
            Assert.That(projects.ProjectIdsOf(two.Session), Is.Empty);
            Assert.That(cleaned, Is.Empty, "the holder leaves cleanup of the removed entries to the caller");
        });
    }

    [Test]
    public async Task TryRemoveIfSame_removes_only_the_entry_that_is_still_current()
    {
        await using var pair = await SessionPair.ConnectAsync();
        RemoteSession session = pair.Session;
        var projects = new RemoteSessionProjects<Entry>();
        var first = new Entry("first");
        var second = new Entry("second");

        Assert.That(projects.TryAdd(session, "p", 0, first, out _), Is.EqualTo(RemoteSessionInsertOutcome.Added));
        Assert.Multiple(() =>
        {
            Assert.That(projects.TryRemoveIfSame(session, "p", second), Is.False);
            Assert.That(projects.Active, Is.EqualTo(new[] { first }));
            Assert.That(projects.TryRemoveIfSame(session, "p", first), Is.True);
            Assert.That(projects.Active, Is.Empty);
            Assert.That(projects.TryRemoveIfSame(session, "p", first), Is.False);
        });
    }

    [Test]
    public async Task Disposal_returns_all_held_entries_once_and_rejects_later_inserts()
    {
        await using var pair = await SessionPair.ConnectAsync();
        RemoteSession session = pair.Session;
        var projects = new RemoteSessionProjects<Entry>();
        var first = new Entry("first");
        var second = new Entry("second");
        var third = new Entry("third");
        long closes = projects.CloseCount(session, "p");

        Assert.That(projects.TryAdd(session, "p", closes, first, out _), Is.EqualTo(RemoteSessionInsertOutcome.Added));
        Assert.That(
            projects.AddOrReplace(session, "q", projects.CloseCount(session, "q"), second, out _),
            Is.EqualTo(RemoteSessionInsertOutcome.Added)
        );

        Entry[] all = projects.ClearAndMarkDisposed();
        Assert.Multiple(() =>
        {
            Assert.That(all, Is.EqualTo(new[] { first, second }));
            Assert.That(projects.IsDisposed, Is.True);
            Assert.That(projects.Active, Is.Empty);
            Assert.That(projects.DisposeAll(), Is.Empty, "entries are returned only once");
        });

        Assert.Multiple(() =>
        {
            Assert.That(
                projects.TryAdd(session, "p", closes, third, out Entry? kept),
                Is.EqualTo(RemoteSessionInsertOutcome.ClosedOrDisposed)
            );
            Assert.That(kept, Is.Null);
            Assert.That(
                projects.AddOrReplace(session, "p", closes, third, out Entry? replaced),
                Is.EqualTo(RemoteSessionInsertOutcome.ClosedOrDisposed)
            );
            Assert.That(replaced, Is.Null);
            Assert.That(
                projects.TryAddOrJoin(
                    session,
                    "p",
                    null,
                    projects.CloseCountsSnapshot(session),
                    third,
                    _ => true,
                    out kept
                ),
                Is.EqualTo(RemoteSessionInsertOutcome.ClosedOrDisposed)
            );
            Assert.That(kept, Is.Null);
            Assert.That(projects.Active, Is.Empty);
        });
    }

    private sealed class Entry(string id, bool selected = false)
    {
        public string Id { get; } = id;

        public bool Selected { get; } = selected;

        public int OpenCount { get; set; } = 1;
    }

    // A host and a client over an in-memory transport, for sessions that really open and close.
    private sealed class SessionPair : IAsyncDisposable
    {
        private readonly RemoteIdentity _hostIdentity;
        private readonly RemoteIdentity _clientIdentity;
        private readonly RemoteHost _host;
        private readonly RemoteClient _client;

        private SessionPair(
            RemoteIdentity hostIdentity,
            RemoteIdentity clientIdentity,
            RemoteHost host,
            RemoteClient client,
            RemoteSession session
        )
        {
            _hostIdentity = hostIdentity;
            _clientIdentity = clientIdentity;
            _host = host;
            _client = client;
            Session = session;
        }

        public RemoteSession Session { get; }

        public static async Task<SessionPair> ConnectAsync()
        {
            RemoteIdentity hostIdentity = RemoteIdentity.Create();
            RemoteIdentity clientIdentity = RemoteIdentity.Create();
            var host = new RemoteHost(
                hostIdentity,
                new RemoteHostOptions { Trust = _ => RemoteTrust.Trusted, Info = new RemotePeerInfo("Beutl", "test") }
            );
            var client = new RemoteClient(
                clientIdentity,
                host.PublicKey,
                new RemoteClientOptions { Info = new RemotePeerInfo("Beutl for iOS", "test") }
            );
            var (phoneEnd, hostEnd) = MemoryTransport.Create();
            Task<RemoteSession?> accepted = host.AcceptAsync(hostEnd);
            RemoteConnection connection = await client.ConnectAsync(phoneEnd).WaitAsync(Timeout);
            RemoteSession? hostSession = await accepted.WaitAsync(Timeout);
            return new SessionPair(
                hostIdentity,
                clientIdentity,
                host,
                client,
                hostSession ?? throw new AssertionException("The host did not accept the session.")
            );
        }

        public async ValueTask DisposeAsync()
        {
            await _client.DisposeAsync();
            await _host.DisposeAsync();
            _hostIdentity.Dispose();
            _clientIdentity.Dispose();
        }
    }

    private sealed class MemoryTransport(Channel<string> incoming, Channel<string> outgoing) : IRemoteTransport
    {
        public static (MemoryTransport, MemoryTransport) Create()
        {
            var a = Channel.CreateUnbounded<string>();
            var b = Channel.CreateUnbounded<string>();
            return (new MemoryTransport(a, b), new MemoryTransport(b, a));
        }

        public async ValueTask SendAsync(string frame, CancellationToken cancellationToken)
        {
            try
            {
                await outgoing.Writer.WriteAsync(frame, cancellationToken);
            }
            catch (ChannelClosedException ex)
            {
                throw new IOException("Closed.", ex);
            }
        }

        public async ValueTask<string?> ReceiveAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await incoming.Reader.ReadAsync(cancellationToken);
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }

        public ValueTask DisposeAsync()
        {
            incoming.Writer.TryComplete();
            outgoing.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
