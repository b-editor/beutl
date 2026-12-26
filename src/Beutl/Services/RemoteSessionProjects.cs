using Beutl.RemoteControl;

namespace Beutl.Services;

// What an insert into RemoteSessionProjects did: added the new entry, found an entry for the same session and project
// already held (and either kept it or reported a conflict), or refused because the holder was disposed or the phone
// had already closed the project (or session) after the caller took the close count.
internal enum RemoteSessionInsertOutcome
{
    Added,
    Existing,
    Conflict,
    ClosedOrDisposed,
    Left,
}

// The per-session project bookkeeping shared by RemotePlaybacks, RemoteTimelines and RemoteProjectOpener: which entry
// each session holds for each project, how many times each session closed each project, and releasing what a session
// holds when it ends. The holder never disposes an entry itself while holding its lock: entries are returned to the
// caller (or handed to the configured cleanup callback) to dispose outside the lock.
internal sealed class RemoteSessionProjects<T>
    where T : class
{
    private readonly object _gate = new();
    private readonly Dictionary<(RemoteSession Session, string ProjectId), T> _entries = [];
    private readonly HashSet<RemoteSession> _tracked = [];

    // Counts each session's closes of a project, so a request that was still looking up the project when the phone
    // left starts nothing.
    private readonly Dictionary<(RemoteSession Session, string ProjectId), long> _closes = [];
    private readonly Func<T, ValueTask>? _cleanup;
    private bool _disposed;

    internal RemoteSessionProjects() { }

    // Called outside the lock for each entry removed when a session ends. Its ValueTask is awaited in turn.
    internal RemoteSessionProjects(Func<T, ValueTask> cleanup)
    {
        _cleanup = cleanup;
    }

    // The entries now, for tests.
    internal IReadOnlyList<T> Active
    {
        get
        {
            lock (_gate)
                return [.. _entries.Values];
        }
    }

    internal bool IsDisposed
    {
        get
        {
            lock (_gate)
                return _disposed;
        }
    }

    internal long CloseCount(RemoteSession session, string projectId)
    {
        lock (_gate)
            return _closes.GetValueOrDefault((session, projectId));
    }

    // The close counts of every project of the session when it was called. RemoteProjectOpener takes one before an
    // open, since the project the open resolves can differ from the one the request named.
    internal Dictionary<string, long> CloseCountsSnapshot(RemoteSession session)
    {
        lock (_gate)
        {
            var snapshot = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var pair in _closes)
            {
                if (pair.Key.Session == session)
                    snapshot[pair.Key.ProjectId] = pair.Value;
            }
            return snapshot;
        }
    }

    internal bool TryGet(RemoteSession session, string projectId, out T? value)
    {
        lock (_gate)
            return _entries.TryGetValue((session, projectId), out value);
    }

    internal bool TryRemoveIfSame(RemoteSession session, string projectId, T existing)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue((session, projectId), out var current) || !ReferenceEquals(current, existing))
                return false;
            _entries.Remove((session, projectId));
            return true;
        }
    }

    // Keeps an entry when the session already holds one for the project: the existing entry wins and is returned,
    // while the caller disposes the new one. The caller tracks the session after a successful add so a session that
    // ends never leaks an entry.
    internal RemoteSessionInsertOutcome TryAdd(
        RemoteSession session,
        string projectId,
        long closesBefore,
        T created,
        out T? existing
    )
    {
        lock (_gate)
        {
            existing = null;
            if (_disposed || session.IsClosed)
                return RemoteSessionInsertOutcome.ClosedOrDisposed;
            if (_closes.GetValueOrDefault((session, projectId)) != closesBefore)
                return RemoteSessionInsertOutcome.Left;
            if (_entries.TryGetValue((session, projectId), out existing))
                return RemoteSessionInsertOutcome.Existing;
            _entries[(session, projectId)] = created;
            return RemoteSessionInsertOutcome.Added;
        }
    }

    // Replaces any entry the session already holds for the project, returning it for the caller to dispose outside
    // the lock. Refuses without changing anything when the holder is disposed, the session closed, or the phone
    // closed the project after the caller took the close count. The caller tracks the session after a successful
    // add.
    internal RemoteSessionInsertOutcome AddOrReplace(
        RemoteSession session,
        string projectId,
        long closesBefore,
        T created,
        out T? replaced
    )
    {
        lock (_gate)
        {
            replaced = null;
            if (_disposed || session.IsClosed)
                return RemoteSessionInsertOutcome.ClosedOrDisposed;
            if (_closes.GetValueOrDefault((session, projectId)) != closesBefore)
                return RemoteSessionInsertOutcome.Left;
            _entries.Remove((session, projectId), out replaced);
            _entries[(session, projectId)] = created;
            return RemoteSessionInsertOutcome.Added;
        }
    }

    // Keeps an existing entry when `join` accepts it (adjusting it under the lock), and reports a conflict when it
    // refuses (never replacing it). `join` must only adjust the entry: it must not dispose anything or call out.
    // The caller tracks the session itself, before throwing any session-closed or conflict error.
    internal RemoteSessionInsertOutcome TryAddOrJoin(
        RemoteSession session,
        string projectId,
        string? alsoId,
        IReadOnlyDictionary<string, long> closesBefore,
        T created,
        Func<T, bool> join,
        out T? kept
    )
    {
        lock (_gate)
        {
            kept = null;
            if (_disposed || session.IsClosed)
                return RemoteSessionInsertOutcome.ClosedOrDisposed;
            if (
                _closes.GetValueOrDefault((session, projectId)) != closesBefore.GetValueOrDefault(projectId)
                || (
                    alsoId is not null
                    && alsoId != projectId
                    && _closes.GetValueOrDefault((session, alsoId)) != closesBefore.GetValueOrDefault(alsoId)
                )
            )
                return RemoteSessionInsertOutcome.Left;
            if (_entries.TryGetValue((session, projectId), out var existing))
            {
                if (!join(existing))
                    return RemoteSessionInsertOutcome.Conflict;
                kept = existing;
                return RemoteSessionInsertOutcome.Existing;
            }
            _entries[(session, projectId)] = created;
            kept = created;
            return RemoteSessionInsertOutcome.Added;
        }
    }

    // Atomically removes any held entry, records the close unless the session already ended, tracks the session
    // (outside the lock, so closes do not leak if it ends without ever holding an entry), and returns the entry for
    // the caller to dispose outside the lock.
    internal T? Close(RemoteSession session, string projectId)
    {
        T? removed;
        lock (_gate)
        {
            _entries.Remove((session, projectId), out removed);
            if (!session.IsClosed)
                _closes[(session, projectId)] = _closes.GetValueOrDefault((session, projectId)) + 1;
        }
        Track(session);
        return removed;
    }

    // Runs `release` on the entry under the lock and removes it when `release` returns true and it is still the
    // current entry. Returns true when it was removed, so the caller disposes it outside the lock. `release` must
    // only adjust the entry: it must not dispose anything or call out.
    internal bool TryRelease(RemoteSession session, string projectId, T existing, Func<T, bool> release)
    {
        lock (_gate)
        {
            bool remove = release(existing);
            if (
                !remove
                || !_entries.TryGetValue((session, projectId), out var current)
                || !ReferenceEquals(current, existing)
            )
                return false;
            _entries.Remove((session, projectId));
            return true;
        }
    }

    // Removes the entries `match` selects and returns them for the caller to clean up outside the lock.
    internal T[] RemoveWhere(Func<T, bool> match)
    {
        lock (_gate)
        {
            List<(RemoteSession Session, string ProjectId)>? keys = null;
            List<T>? removed = null;
            foreach (var pair in _entries)
            {
                if (!match(pair.Value))
                    continue;
                keys ??= [];
                removed ??= [];
                keys.Add(pair.Key);
                removed.Add(pair.Value);
            }
            if (keys is null)
                return [];
            foreach (var key in keys)
                _entries.Remove(key);
            return [.. removed!];
        }
    }

    // The projects the session holds, for tests.
    internal IReadOnlyList<string> ProjectIdsOf(RemoteSession session)
    {
        lock (_gate)
        {
            List<string> ids = [];
            foreach (var key in _entries.Keys)
            {
                if (key.Session == session)
                    ids.Add(key.ProjectId);
            }
            return [.. ids];
        }
    }

    // Marks disposed and clears every held entry, returning them once for the caller to dispose outside the lock.
    internal T[] ClearAndMarkDisposed()
    {
        lock (_gate)
        {
            _disposed = true;
            T[] all = [.. _entries.Values];
            _entries.Clear();
            return all;
        }
    }

    internal T[] DisposeAll() => ClearAndMarkDisposed();

    internal void Track(RemoteSession session)
    {
        if (session.IsClosed)
        {
            _ = EndSessionAsync(session);
            return;
        }
        lock (_gate)
        {
            if (!_tracked.Add(session))
                return;
        }
        session.Closed += (_, _) => _ = EndSessionAsync(session);
        // It may have ended before the handler was added.
        if (session.IsClosed)
            _ = EndSessionAsync(session);
    }

    private async Task EndSessionAsync(RemoteSession session)
    {
        T[] ended;
        lock (_gate)
        {
            var keys = _entries.Keys.Where(key => key.Session == session).ToArray();
            ended = [.. keys.Select(key => _entries[key])];
            foreach (var key in keys)
                _entries.Remove(key);
            foreach (var key in _closes.Keys.Where(key => key.Session == session).ToArray())
                _closes.Remove(key);
            _tracked.Remove(session);
        }
        if (_cleanup is not { } cleanup)
            return;
        foreach (var entry in ended)
            await cleanup(entry).ConfigureAwait(false);
    }
}
