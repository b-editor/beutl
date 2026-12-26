namespace Beutl.Services;

// What keeps a session busy. A kind names the source of a lease; the idle unloader counts the leases of every kind
// but those its own unload causes.
internal enum SessionActivityKind
{
    // An output or export reserving the project's files, or an output profile running.
    Output,
    ProjectFileWrite,
    EditorFileOpen,
    WorktreeMutation,

    // Slow work shown over the project's editors, such as a close or a version-control cycle.
    Lifecycle,

    // An auto-save from the moment an edit queues it until its files are written.
    AutoSave,

    // Work of the version control tracking the project, including a save snapshot waiting for the gate.
    VersionControl,

    // An agent thread running a turn on the project.
    AgentThread,

    // Preview playback of one of the project's scenes, until its render loop has drained.
    Playback,

    // A media-fingerprint scan of a scene editor, from the moment it is queued until its file is written.
    MediaFingerprints,

    // Work a tool tab runs for the project: a download, a shell, or a cut or silence analysis.
    ToolWork,

    // The idle unloader saving and closing the session, which keeps a second unload from starting meanwhile.
    IdleUnload,

    // A phone that opened the project over remote control and has not left it (#5526).
    RemoteClient,
}

// The work running for one session, as leases. Each source of work takes a lease when it starts and disposes it on
// every path out, so "nothing runs for this session" is decided from the leases alone rather than by polling the
// view models. The editor workspace of a project (keyed by the editor service and the project file) owns one.
// Leases can be taken and disposed from any thread.
internal sealed class SessionActivityTracker
{
    private readonly object _sync = new();
    private readonly TimeProvider _timeProvider;
    private readonly Action? _idle;
    private readonly int[] _counts = new int[Enum.GetValues<SessionActivityKind>().Length];
    private int _activeLeases;
    private long _lastIdleSince;
    private long _leasesBegun;

    // idle runs, outside the tracker's lock and on the thread that disposed the last lease, each time the last
    // lease ends.
    internal SessionActivityTracker(TimeProvider? timeProvider = null, Action? idle = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _idle = idle;
        _lastIdleSince = _timeProvider.GetTimestamp();
    }

    internal bool HasActiveLeases
    {
        get
        {
            lock (_sync)
            {
                return _activeLeases != 0;
            }
        }
    }

    // The timestamp (TimeProvider.GetTimestamp) at which the last lease ended, or the tracker was made if none was
    // ever taken. It moves on each time the session becomes idle, so a finished job re-arms an idle timeout; while a
    // lease is held it still reads the previous moment, so a reader checks HasActiveLeases first.
    internal long LastIdleSince
    {
        get
        {
            lock (_sync)
            {
                return _lastIdleSince;
            }
        }
    }

    // How many leases have been taken since the tracker was made. It changes whenever work starts for the session, so
    // a reader that kept it can tell whether anything has run since, even work that has already ended.
    internal long LeasesBegun
    {
        get
        {
            lock (_sync)
            {
                return _leasesBegun;
            }
        }
    }

    // The leases of kind held now, for tests.
    internal int CountOf(SessionActivityKind kind)
    {
        lock (_sync)
        {
            return _counts[(int)kind];
        }
    }

    // The leases held now of every kind but those of kinds.
    internal int CountExcept(params SessionActivityKind[] kinds)
    {
        lock (_sync)
        {
            int count = _activeLeases;
            foreach (SessionActivityKind kind in kinds.Distinct())
                count -= _counts[(int)kind];

            return count;
        }
    }

    // Keeps the session busy until the returned lease is disposed. Disposing it twice ends it once.
    internal IDisposable Begin(SessionActivityKind kind)
    {
        if ((uint)kind >= (uint)_counts.Length)
            throw new ArgumentOutOfRangeException(nameof(kind));

        lock (_sync)
        {
            _counts[(int)kind]++;
            _activeLeases++;
            _leasesBegun++;
        }

        return new Lease(this, kind);
    }

    private void End(SessionActivityKind kind)
    {
        bool idle;
        lock (_sync)
        {
            _counts[(int)kind]--;
            idle = --_activeLeases == 0;
            if (idle)
                _lastIdleSince = _timeProvider.GetTimestamp();
        }

        if (idle)
            _idle?.Invoke();
    }

    private sealed class Lease(SessionActivityTracker owner, SessionActivityKind kind) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.End(kind);
        }
    }
}
