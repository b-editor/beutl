using Beutl.Editor.Components.OutputTab;
using Beutl.Logging;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ProjectSync;

// What the user does in a window with projects on other computers, and what the window tells of it. Used on the UI thread.
internal sealed class ProjectSyncCommands : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<ProjectSyncCommands>();
    private readonly ProjectSynchronizer _synchronizer;
    private readonly ProjectService _projects;
    private readonly EditorService _editors;
    private readonly INotificationService _notifications;
    private readonly CancellationTokenSource _closing = new();
    // The projects that this window has sent, until all of a project is there.
    private readonly List<Sending> _sending = [];

    // Told is what the user knows of what is wrong.
    private sealed class Sending(string file, RemotePublicKey computer) : IDisposable
    {
        private CancellationTokenSource? _notice;

        public string File => file;

        public RemotePublicKey Computer => computer;

        // The overview knows of it.
        public bool IsSeen { get; set; }

        public ProjectSyncProblem? Told { get; set; }

        // One notice at a time: the next one takes its place.
        public CancellationToken BeginNotice()
        {
            Dispose();
            _notice = new CancellationTokenSource();
            return _notice.Token;
        }

        public void Dispose()
        {
            _notice?.Cancel();
            _notice?.Dispose();
            _notice = null;
        }
    }

    public ProjectSyncCommands(
        ProjectSynchronizer synchronizer, ProjectSyncOverview overview, ProjectService projects, EditorService editors, INotificationService notifications)
    {
        _synchronizer = synchronizer;
        _projects = projects;
        _editors = editors;
        _notifications = notifications;
        Overview = overview;
        Overview.Changed += FollowSending;
    }

    public ProjectSyncOverview Overview { get; }

    // Whether the versions of the project of a file are kept, so that one that is not used any more is among them.
    public bool HasHistory(string file)
        => _projects.Sessions.Find(file) is { } session && _editors.WorkspaceFor(session).ProjectVersionControlService.Value?.Repository is not null;

    // Has another computer make a copy of a project, and keeps the two the same from then on.
    public async Task SendAsync(string file, RemotePublicKey computer)
    {
        if (Overview.IsPreparing(file)) return;

        string name = Overview.GetName(computer);
        (int Count, long Size) elsewhere;
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        try
        {
            using IDisposable preparing = Overview.Prepare(file, ending.Cancel);
            if (!await SaveAsync(file)) return;
            elsewhere = await _synchronizer.SendAsync(file, computer, ending.Token);
        }
        catch (Exception ex)
        {
            Report(ex, string.Format(SyncStrings.CannotSend, name), name, ending.Token);
            return;
        }

        _sending.RemoveAll(sending => sending.File == file && sending.Computer.Equals(computer));
        var sent = new Sending(file, computer);
        _sending.Add(sent);
        // The other computer gets more than what one sees in the folder of the project.
        if (elsewhere.Count > 0)
        {
            _notifications.Show(new Notification(
                string.Format(SyncStrings.Sending, name),
                // A number and its unit stay in one line.
                string.Format(SyncStrings.Sending_Elsewhere, elsewhere.Count, ExportFormat.Size(elsewhere.Size).Replace(' ', '\u00A0')),
                Expiration: Timeout.InfiniteTimeSpan,
                Actions: [new NotificationAction(Strings.Cancel, () => _ = LeaveAsync(file, computer))])
            {
                CancellationToken = sent.BeginNotice(),
            });
        }

        Overview.Refresh();
    }

    private void FollowSending()
    {
        foreach (Sending sending in _sending.ToArray())
        {
            string name = Overview.GetName(sending.Computer);
            SyncedStatus? status = Overview.GetStatuses(sending.File).FirstOrDefault(status => status.Computer.Equals(sending.Computer));
            if (status is null)
            {
                // Somebody has ended it.
                if (sending.IsSeen) End(sending);
                continue;
            }

            sending.IsSeen = true;
            // Nobody can tell what of it is there while the other computer is away.
            if (!status.IsOnline) continue;

            if (status.Version.Length > 0 && status.State is not (SyncedState.Sending or SyncedState.Receiving) && status.ProblemThere is null)
            {
                End(sending);
                _notifications.ShowSuccess(
                    string.Format(SyncStrings.Sent, name), status.HasHistory ? SyncStrings.Sent_History_Message : SyncStrings.Sent_Message, TimeSpan.FromSeconds(5));
            }
            else if (status.ProblemThere != sending.Told)
            {
                sending.Told = status.ProblemThere;
                CancellationToken token = sending.BeginNotice();
                if (status.ProblemThere is not { } problem) continue;

                _notifications.Show(new Notification(
                    string.Format(SyncStrings.CannotSend, name), ProjectSyncText.Explain(problem, name, isThere: true), NotificationType.Warning,
                    Expiration: Timeout.InfiniteTimeSpan,
                    Actions: [new NotificationAction(ExportStrings.Retry, () => _ = SynchronizeAsync(sending.File, sending.Computer))])
                {
                    CancellationToken = token,
                });
            }
        }
    }

    private void End(Sending sending)
    {
        _sending.Remove(sending);
        sending.Dispose();
    }

    // Shows a project of another computer: the copy here, or one that is made now and kept the same with it.
    public async Task OpenAsync(RemotePublicKey computer, RemoteProject project)
    {
        if (Overview.FindCopy(computer, project.Id) is { } copy)
        {
            await _projects.EnsureSessionAsync(copy);
            return;
        }

        string key = ProjectSyncOverview.GetKey(computer, project.Id), name = Overview.GetName(computer);
        if (Overview.IsPreparing(key)) return;

        long asked = _projects.GetLastOpenRequest();
        string file;
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        try
        {
            using IDisposable preparing = Overview.Prepare(key, ending.Cancel);
            file = await _synchronizer.CopyHereAsync(computer, project.Id, ending.Token);
        }
        catch (Exception ex)
        {
            Report(ex, string.Format(SyncStrings.CannotReceive, name), name, ending.Token);
            return;
        }

        // That can have taken a while, and whoever has opened something else meanwhile stays there. The copy is in the list.
        if (!_closing.IsCancellationRequested && _projects.GetLastOpenRequest() == asked) await _projects.EnsureSessionAsync(file);
    }

    // Sends what is new here and takes in what is new there, now. This and the next ones return false when nothing came of it, which the
    // user has been told then.
    public Task<bool> SynchronizeAsync(string file, RemotePublicKey computer)
        => ChangeAsync(file, computer, project => _synchronizer.SynchronizeAsync(project, computer, _closing.Token));

    // For a project that both computers have changed.
    public Task<bool> ChooseAsync(string file, RemotePublicKey computer, bool isOther)
        => ChangeAsync(file, computer, project => _synchronizer.ChooseAsync(project, computer, isOther));

    // Takes back what has come from the computer.
    public Task<bool> UndoAsync(string file, RemotePublicKey computer) => ChangeAsync(file, computer, _synchronizer.UndoAsync);

    private async Task<bool> ChangeAsync(string file, RemotePublicKey computer, Func<Guid, Task<bool>> change)
    {
        string name = Overview.GetName(computer), title = string.Format(SyncStrings.CannotSynchronize, name);
        try
        {
            if (!await SaveAsync(file)) return false;
            if (_synchronizer.Find(file) is not { } project || await change(project.Id)) return true;

            ProjectSyncProblem? problem = _synchronizer.GetStatuses(file).FirstOrDefault(status => status.Computer.Equals(computer))?.Problem;
            _notifications.ShowError(
                title, problem is { } known ? ProjectSyncText.Explain(known, name, isThere: false) : MessageStrings.ProjectBusyCannotRename, TimeSpan.FromSeconds(10));
        }
        catch (Exception ex)
        {
            Report(ex, title, name, _closing.Token);
        }

        return false;
    }

    public void SetAutomatic(string file, RemotePublicKey computer, bool isAutomatic)
    {
        if (_synchronizer.Find(file) is { } project) _synchronizer.SetAutomatic(project.Id, computer, isAutomatic);
    }

    // Both computers go on with what they have.
    public async Task LeaveAsync(string file, RemotePublicKey computer)
    {
        if (_synchronizer.Find(file) is { } project) await _synchronizer.LeaveAsync(project.Id, computer);
    }

    // What the user sees is what goes to the other computer. When it cannot be saved, the user is told so, and nothing goes.
    private async Task<bool> SaveAsync(string file)
    {
        // Another window can have it.
        if (_projects.Sessions.Ledger.FindWindow(file) is not { } window || window.Find(file) is not { } session
            || window.Services.FirstOrDefault() is not { Editors: { } editors }) return true;

        EditorWorkspace workspace = editors.WorkspaceFor(session);
        return !workspace.HasUnsavedChanges || await workspace.SaveSceneEditorsBeforeCloseAsync(workspace.TabItems);
    }

    private void Report(Exception exception, string title, string computer, CancellationToken cancellationToken)
    {
        if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested) return;

        _logger.LogWarning(exception, "A project could not be sent to another computer, or got from it.");
        _notifications.ShowError(title, ProjectSyncText.Explain(exception, computer), TimeSpan.FromSeconds(10));
    }

    public void Dispose()
    {
        Overview.Changed -= FollowSending;
        _closing.Cancel();
        foreach (Sending sending in _sending) sending.Dispose();
        _sending.Clear();
    }
}
