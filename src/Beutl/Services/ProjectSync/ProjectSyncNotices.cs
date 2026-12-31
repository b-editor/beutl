using Beutl.Logging;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ProjectSync;

// Tells the user of a window what other computers have to do with the project that the window shows, where the user can do something
// about it. Used on the UI thread.
internal sealed class ProjectSyncNotices : IDisposable
{
    private const string LfsPage = "https://git-lfs.com/";
    private readonly ILogger _logger = Log.CreateLogger<ProjectSyncNotices>();
    private readonly ProjectSynchronizer _synchronizer;
    private readonly ProjectSyncOverview _overview;
    private readonly ProjectSyncCommands _commands;
    private readonly ProjectService _projects;
    private readonly INotificationService _notifications;
    // Those that are there, by what they are about.
    private readonly Dictionary<Subject, CancellationTokenSource> _shown = [];
    // What the user has read, for as long as the project is open.
    private readonly HashSet<Subject> _read = [];
    // The notices that offer to go back, by project, with the version that they lead to. They stay among the earlier ones for a while.
    private readonly Dictionary<string, (PreviousVersion Version, CancellationTokenSource Shown)> _undo = [];
    private string? _file, _canonicalFile;
    // The overview has not been made since the project was opened.
    private bool _isOpening;

    private enum Kind
    {
        // Both computers have changed the project.
        Both,
        // The other computer has changed it, and this one has it open or does not take changes in by itself.
        New,
        OpenThere,
        // The version history cannot come.
        NoLfs,
    }

    // Version is what the other computer has. The user hears again when that is another one.
    private sealed record Subject(Kind Kind, RemotePublicKey Computer, string Version);

    public ProjectSyncNotices(
        ProjectSynchronizer synchronizer, ProjectSyncOverview overview, ProjectSyncCommands commands, ProjectService projects, INotificationService notifications)
    {
        _synchronizer = synchronizer;
        _overview = overview;
        _commands = commands;
        _projects = projects;
        _notifications = notifications;
        _projects.TransitionCommitted += OnTransitionCommitted;
        _overview.Changed += Update;
    }

    private void OnTransitionCommitted(ProjectService.ProjectTransitionCommit commit)
    {
        if (commit.Change == ProjectService.ProjectSessionChange.Activated)
        {
            Clear();
            _file = commit.Session.FilePath;
            _canonicalFile = commit.Session.CanonicalFile;
            if (commit.TakenInFrom is { } computer) ShowTakenIn(_file, computer);
            _isOpening = true;
            _overview.Refresh();
        }
        else if (commit.Change != ProjectService.ProjectSessionChange.Loaded && commit.Session.FilePath == _file)
        {
            Clear();
        }
    }

    private void Clear()
    {
        _file = _canonicalFile = null;
        _read.Clear();
        foreach (Subject subject in _shown.Keys.ToArray()) Dismiss(subject);
    }

    private void Update()
    {
        foreach ((string changed, (PreviousVersion version, CancellationTokenSource shown)) in _undo.ToArray())
        {
            if (_synchronizer.Find(changed)?.Previous == version) continue;

            _undo.Remove(changed);
            shown.Cancel();
        }

        if (_file is not { } file) return;

        IReadOnlyList<SyncedStatus> statuses = _overview.GetStatuses(file, _canonicalFile);
        Subject[] subjects =
        [
            .. statuses.Select(Find).OfType<Subject>(),
            .. statuses.Where(status => status is { NeedsLfs: true, State: not SyncedState.Both }).Select(status => new Subject(Kind.NoLfs, status.Computer, "")),
        ];
        _isOpening = false;
        // That it is open there matters at the beginning, and until it is closed there.
        foreach (Subject subject in _shown.Keys.Where(subject => !subjects.Contains(subject)
                     && !(subject.Kind == Kind.OpenThere && statuses.Any(status => status.Computer.Equals(subject.Computer) && status.IsOpenThere))).ToArray())
            Dismiss(subject);
        foreach (Subject subject in subjects.Where(subject => !_shown.ContainsKey(subject) && !_read.Contains(subject))) Show(file, subject);
    }

    private Subject? Find(SyncedStatus status) => status switch
    {
        { State: SyncedState.Both } => new Subject(Kind.Both, status.Computer, status.Version),
        { State: SyncedState.New, HasArrived: true } or { State: SyncedState.New, IsAutomatic: false, IsOnline: true } => new Subject(Kind.New, status.Computer, status.Version),
        { IsOpenThere: true } when _isOpening => new Subject(Kind.OpenThere, status.Computer, ""),
        _ => null,
    };

    private void Show(string file, Subject subject)
    {
        string name = _overview.GetName(subject.Computer);
        // Closing the project is what the notice is for as well, and by then it has another file, or none.
        Notification notification = subject.Kind switch
        {
            Kind.Both => new Notification(
                SyncStrings.Both_Title,
                $"{string.Format(SyncStrings.Both_Message, name)}\n{(_commands.HasHistory(file) ? SyncStrings.Both_History : SyncStrings.Both_Project)}",
                NotificationType.Warning,
                Actions:
                [
                    new NotificationAction(string.Format(SyncStrings.UseOther, name), () => Run(subject, () => _commands.ChooseAsync(file, subject.Computer, isOther: true))),
                    new NotificationAction(SyncStrings.UseThis, () => Run(subject, () => _commands.ChooseAsync(file, subject.Computer, isOther: false))),
                ]),
            Kind.New => new Notification(
                string.Format(SyncStrings.New_Title, name), SyncStrings.New_Message,
                Actions:
                [
                    new NotificationAction(SyncStrings.TakeIn, () => Run(subject, () => _commands.SynchronizeAsync(file, subject.Computer))) { IsPrimary = true },
                    new NotificationAction(SyncStrings.NotNow, () => _read.Add(subject)),
                ]),
            Kind.NoLfs => new Notification(
                string.Format(SyncStrings.NoLfs_Title, name), SyncStrings.NoLfs_Message, NotificationType.Warning,
                Actions: [new NotificationAction(SyncStrings.DownloadLfs, () => AppUpdateController.OpenUrl(_notifications, LfsPage))]),
            _ => new Notification(
                string.Format(SyncStrings.OpenThere_Title, name), SyncStrings.OpenThere_Message,
                Actions: [new NotificationAction(SyncStrings.GoOnHere, () => _read.Add(subject))]),
        };
        var shown = new CancellationTokenSource();
        _shown[subject] = shown;
        // However it goes, it does not come back while the project is open.
        _notifications.Show(notification with { Expiration = Timeout.InfiniteTimeSpan, CancellationToken = shown.Token, OnClose = () => _read.Add(subject) });
    }

    private void Dismiss(Subject subject)
    {
        if (!_shown.Remove(subject, out CancellationTokenSource? shown)) return;

        shown.Cancel();
        shown.Dispose();
    }

    private void ShowTakenIn(string file, RemotePublicKey computer)
    {
        if (_undo.Remove(file, out var before)) before.Shown.Cancel();
        if (_synchronizer.Find(file)?.Previous is not { } version) return;

        var shown = new CancellationTokenSource();
        _undo[file] = (version, shown);
        bool hasHistory = _synchronizer.GetStatuses(file).Any(status => status.Computer.Equals(computer) && status.HasHistory);
        _notifications.Show(new Notification(
            string.Format(SyncStrings.TakenIn, _overview.GetName(computer)), hasHistory ? SyncStrings.TakenIn_History_Message : SyncStrings.TakenIn_Message,
            Expiration: TimeSpan.FromSeconds(10),
            Actions: [new NotificationAction(Strings.Undo, () => Undo(file, computer, version))])
        {
            CancellationToken = shown.Token,
        });
    }

    private async void Undo(string file, RemotePublicKey computer, PreviousVersion version)
    {
        try
        {
            // Something else would be taken back otherwise.
            if (_synchronizer.Find(file)?.Previous == version && !await _commands.UndoAsync(file, computer)) ShowTakenIn(file, computer);
        }
        catch (Exception ex)
        {
            Report(ex);
        }
    }

    // The notice comes back when nothing came of it.
    private async void Run(Subject subject, Func<Task<bool>> action)
    {
        try
        {
            if (await action() || !_shown.ContainsKey(subject)) return;

            Dismiss(subject);
            Update();
        }
        catch (Exception ex)
        {
            Report(ex);
        }
    }

    private void Report(Exception exception)
    {
        _logger.LogError(exception, "Could not change the version of a project that another computer shares.");
        _notifications.ShowError(string.Empty, MessageStrings.OperationFailed);
    }

    public void Dispose()
    {
        _projects.TransitionCommitted -= OnTransitionCommitted;
        _overview.Changed -= Update;
        Clear();
    }
}
