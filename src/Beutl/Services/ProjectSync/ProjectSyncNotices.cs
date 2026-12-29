using Beutl.Logging;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ProjectSync;

// Tells the user of a window what other computers have to do with the project that the window shows, where the user can do something
// about it. Used on the UI thread.
internal sealed class ProjectSyncNotices : IDisposable
{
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
    private string? _file;
    // The overview has not been made since the project was opened.
    private bool _isOpening;

    private enum Kind
    {
        // Both computers have changed the project.
        Both,
        // The other computer has changed it, and this one has it open or does not take changes in by itself.
        New,
        OpenThere,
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
        _file = null;
        _read.Clear();
        foreach (Subject subject in _shown.Keys.ToArray()) Dismiss(subject);
    }

    private void Update()
    {
        if (_file is not { } file) return;

        IReadOnlyList<SyncedStatus> statuses = _overview.GetStatuses(file);
        Subject[] subjects = [.. statuses.Select(Find).OfType<Subject>()];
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
                    new NotificationAction(string.Format(SyncStrings.UseOther, name), () => Run(file, project => _synchronizer.ChooseAsync(project.Id, subject.Computer, isOther: true))),
                    new NotificationAction(SyncStrings.UseThis, () => Run(file, project => _synchronizer.ChooseAsync(project.Id, subject.Computer, isOther: false))),
                ]),
            Kind.New => new Notification(
                string.Format(SyncStrings.New_Title, name), SyncStrings.New_Message,
                Actions:
                [
                    new NotificationAction(SyncStrings.TakeIn, () => _ = _commands.SynchronizeAsync(file, subject.Computer)) { IsPrimary = true },
                    new NotificationAction(SyncStrings.NotNow, () => _read.Add(subject)),
                ]),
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

    private void ShowTakenIn(string file, RemotePublicKey computer) => _notifications.ShowInformation(
        string.Format(SyncStrings.TakenIn, _overview.GetName(computer)), SyncStrings.TakenIn_Message, TimeSpan.FromSeconds(10),
        actions: [new NotificationAction(Strings.Undo, () => Run(file, project => _synchronizer.UndoAsync(project.Id)))]);

    private async void Run(string file, Func<SyncedProject, Task> action)
    {
        try
        {
            if (_synchronizer.Find(file) is { } project) await action(project);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not change the version of a project that another computer shares.");
            _notifications.ShowError(string.Empty, MessageStrings.OperationFailed);
        }
    }

    public void Dispose()
    {
        _projects.TransitionCommitted -= OnTransitionCommitted;
        _overview.Changed -= Update;
        Clear();
    }
}
