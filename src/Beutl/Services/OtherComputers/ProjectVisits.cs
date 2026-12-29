using Beutl.Logging;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.OtherComputers;

// Tells the user that another computer has a project of this one open, for as long as it does, and lets the user end that. Nothing that
// this computer shows changes by it, so nobody would notice otherwise. close ends what a session does with a project. On any thread.
internal sealed class ProjectVisits(
    INotificationService notifications, Func<RemotePublicKey, string> getName, Func<RemoteSession, string, Task> close) : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<ProjectVisits>();
    private readonly object _gate = new();
    private readonly Dictionary<(RemotePublicKey Computer, string Project), Visit> _visits = [];
    private readonly HashSet<RemoteSession> _followed = [];
    private bool _isDisposed;

    // A computer that connects again has a second session for a while, and one notice.
    private sealed class Visit
    {
        public HashSet<RemoteSession> Sessions { get; } = [];

        public CancellationTokenSource Notice { get; } = new();
    }

    public void Begin(RemoteSession session, RemoteProject project)
    {
        (RemotePublicKey Computer, string Project) key = (session.Peer, project.Id);
        CancellationToken? notice = null;
        lock (_gate)
        {
            if (_isDisposed) return;

            if (!_visits.TryGetValue(key, out Visit? visit))
            {
                _visits[key] = visit = new Visit();
                notice = visit.Notice.Token;
            }

            visit.Sessions.Add(session);
            if (_followed.Add(session)) session.Closed += OnClosed;
        }

        if (notice is { } token)
        {
            notifications.Show(new Notification(
                string.Format(SyncStrings.Visit_Title, getName(session.Peer)), string.Format(SyncStrings.Visit_Message, project.Name),
                Expiration: Timeout.InfiniteTimeSpan, Actions: [new NotificationAction(SyncStrings.Visit_End, () => _ = EndAsync(key))])
            {
                CancellationToken = token,
            });
        }

        // It may have ended before anybody listened.
        if (session.IsClosed) Leave(session, _ => true);
    }

    // The other computer has closed the project.
    public void End(RemoteSession session, string project) => Leave(session, id => id == project);

    private void OnClosed(object? sender, string? reason) => Leave((RemoteSession)sender!, _ => true);

    private void Leave(RemoteSession session, Func<string, bool> isProject)
    {
        var ended = new List<Visit>();
        lock (_gate)
        {
            foreach (((RemotePublicKey, string Project) key, Visit visit) in _visits.ToArray())
            {
                if (!isProject(key.Project) || !visit.Sessions.Remove(session) || visit.Sessions.Count > 0) continue;

                _visits.Remove(key);
                ended.Add(visit);
            }

            if (session.IsClosed && _followed.Remove(session)) session.Closed -= OnClosed;
        }

        foreach (Visit visit in ended) visit.Notice.Cancel();
    }

    private async Task EndAsync((RemotePublicKey Computer, string Project) key)
    {
        Visit? visit;
        lock (_gate)
        {
            if (!_visits.Remove(key, out visit)) return;
        }

        visit.Notice.Cancel();
        foreach (RemoteSession session in visit.Sessions)
        {
            try
            {
                session.NotifyAs(RemoteProjectMethods.Ended, new RemoteProjectEnded(key.Project));
                await close(session, key.Project).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "What another computer does with a project was not ended in order.");
            }
        }
    }

    public void Dispose()
    {
        Visit[] visits;
        lock (_gate)
        {
            _isDisposed = true;
            visits = [.. _visits.Values];
            _visits.Clear();
            foreach (RemoteSession session in _followed) session.Closed -= OnClosed;
            _followed.Clear();
        }

        foreach (Visit visit in visits) visit.Notice.Cancel();
    }
}
