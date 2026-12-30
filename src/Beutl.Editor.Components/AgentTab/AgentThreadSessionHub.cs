using System.Reactive.Linq;
using System.Reactive.Subjects;
using Beutl.Agents;
using Beutl.Logging;
using Beutl.Services;
using Beutl.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab;

internal sealed class AgentThreadSessionHub(string beutlHome, IAgentNotificationSoundPlayer? soundPlayer = null) : IAsyncDisposable
{
    // How the agent tab compares project and attachment paths: ignoring case on Windows only.
    internal static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // The hubs of every window, as a tab of any of them can show a draft that unsent messages go back into.
    private static readonly List<AgentThreadSessionHub> s_hubs = [];

    private readonly FileStream? _attachmentLease = AgentAttachmentSweep.OpenLease(beutlHome);
    private readonly AgentDraftStore _drafts = new(beutlHome);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly BehaviorSubject<int> _runningCount = new(0);
    private readonly Dictionary<string, AgentProjectThreadSessions> _projects = new(PathComparer);

    // The leases keeping busy the session of each project whose threads run, have background work, or have a message
    // waiting for its time, by project path.
    private readonly Dictionary<string, IDisposable> _projectActivities = new(PathComparer);

    // The notices on usage limits that the user has closed, by AgentUsageNotice.Key. A limit is the same in every tab.
    private readonly HashSet<string> _closedUsageNotices = new(StringComparer.Ordinal);

    public event Action? UsageNoticeClosed;

    public IObservable<int> RunningCount => _runningCount.DistinctUntilChanged();

    // Keeps the session of the project at a path busy until the returned lease is disposed, which happens once no thread
    // of that project runs, has a command in the background, or has a message waiting for its time any more. Null leaves
    // sessions alone.
    internal Func<string, IDisposable?>? BeginProjectActivity { get; set; }

    public AgentProjectThreadSessions ForProject(string projectPath)
    {
        ObjectDisposedException.ThrowIf(_lifetime.IsCancellationRequested, this);
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        if (!_projects.TryGetValue(path, out var project))
        {
            if (_projects.Count == 0)
                s_hubs.Add(this);
            _projects.Add(path, project = new(path, _drafts, _lifetime.Token, soundPlayer, NotifyRunningChanged));
        }
        return project;
    }

    internal static AgentProjectThreadSessions[] ProjectsOfEveryWindow()
        => [.. s_hubs.SelectMany(hub => hub._projects.Values)];

    public bool IsUsageNoticeClosed(string key) => _closedUsageNotices.Contains(key);

    public void CloseUsageNotice(string key)
    {
        if (_closedUsageNotices.Add(key))
            UsageNoticeClosed?.Invoke();
    }

    // Stops the running turns of each project that isLoaded no longer finds in the window, as one the user closed, moved to
    // another window or renamed, and leaves reason in their threads. Their queued messages return to their drafts. The
    // provider sessions of its threads end too, with the commands in their background.
    public void StopTurnsOfProjectsNotLoaded(Func<string, bool> isLoaded, string reason)
    {
        if (_lifetime.IsCancellationRequested)
            return;

        foreach ((string path, AgentProjectThreadSessions project) in _projects.ToArray())
        {
            if (!project.IsLeaving && project.HasStateToLeave && !isLoaded(path))
                project.Leave(reason);
        }
    }

    private void NotifyRunningChanged()
    {
        if (_lifetime.IsCancellationRequested)
            return;
        UpdateProjectActivities();
        _runningCount.OnNext(_projects.Values.Sum(project => project.RunningCount));
    }

    private void UpdateProjectActivities()
    {
        foreach ((string path, AgentProjectThreadSessions project) in _projects)
        {
            bool working = project.HasWork;
            if (working && !_projectActivities.ContainsKey(path))
            {
                if (BeginProjectActivity?.Invoke(path) is { } activity)
                    _projectActivities.Add(path, activity);
            }
            else if (!working && _projectActivities.Remove(path, out IDisposable? ended))
            {
                ended.Dispose();
            }
        }
    }

    private void EndProjectActivities()
    {
        IDisposable[] activities = [.. _projectActivities.Values];
        _projectActivities.Clear();
        foreach (IDisposable activity in activities)
            activity.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_lifetime.IsCancellationRequested)
            return;

        await _lifetime.CancelAsync();
        try
        {
            await Task.WhenAll(_projects.Values.Select(project => project.ShutdownAsync()));
        }
        finally
        {
            s_hubs.Remove(this);
            // The threads have stopped, or failed to; either way no session waits on them any more.
            _attachmentLease?.Dispose();
            EndProjectActivities();
        }

        if (_attachmentLease != null && !_projects.Values.Any(project => project.DraftWriteFailed))
            await Task.Run(() => AgentAttachmentSweep.Run(_attachmentLease.Name));

        _projects.Clear();
        _runningCount.OnNext(0);
        _runningCount.Dispose();
        _lifetime.Dispose();
    }
}

internal enum AgentThreadNotificationKind { Approval, Question, Completed, Failed }

internal sealed class AgentProjectThreadSessions(string path, AgentDraftStore drafts, CancellationToken lifetime,
    IAgentNotificationSoundPlayer? soundPlayer, Action onRunningChanged)
{
    private static readonly ILogger s_logger = Log.CreateLogger<AgentProjectThreadSessions>();
    private readonly Dictionary<Guid, AgentThreadController> _controllers = [];
    // The threads that ran here, whose provider sessions may still be open: each has a process that works in the project's
    // folder.
    private readonly Dictionary<Guid, AgentRuntimeManager> _sessions = [];
    private readonly Dictionary<Guid, int> _viewers = [];
    // The tabs that show each controller. An idle controller that no tab shows is released, so its transcript can go.
    private readonly Dictionary<Guid, int> _shown = [];

    private sealed class Edit(AgentDraft? draft, long version, long baseVersion = 0)
    {
        public AgentDraft? Draft => draft;
        public AgentDraftStore.SaveAttempt Attempt { get; } = new(version, draft);
        public long Version => Attempt.Version;
        public long BaseVersion { get; } = baseVersion;
        public Task? Save { get; set; }
    }

    private readonly Dictionary<string, Edit> _liveDrafts = [];
    // Keep failed edits and their file references even after a later save has superseded them.
    private readonly Dictionary<string, List<Edit>> _unwritten = [];
    private readonly Dictionary<string, object> _draftSlotOwners = [];
    private readonly HashSet<Guid> _naming = [];
    // The editors of the project's open Agent tabs and their scenes, oldest first. Queued messages run in one of them.
    private readonly List<(IEditorContext Editor, object? Scene)> _editors = [];
    // How often unsent messages have gone back into each draft, for a tab that reads one meanwhile.
    private readonly Dictionary<string, int> _recoveries = [];
    private Task _leaving = Task.CompletedTask;
    private Task _draftWrites = Task.CompletedTask;
    private Task _metadataWork = Task.CompletedTask;

    public string ProjectPath => path;
    public CancellationToken Lifetime => lifetime;
    public int RunningCount => _controllers.Values.Count(controller => controller.IsRunning);
    public bool HasWork => _controllers.Values.Any(controller =>
        controller.IsRunning || controller.HasBackgroundWork || controller.HasScheduledMessages);
    public event Action<Guid>? StateChanged;
    public event Action<Guid, AgentThreadMetadata?>? MetadataChanged;
    public event Action<Guid, DateTimeOffset?, DateTimeOffset?>? ActivityChanged;
    public event Action<Guid>? ActivityNotified;
    public event Action<string, AgentDraft?, object?, long>? DraftChanged;
    public event Action? FlushingDrafts;
    public event Action? LeavingStateChanged;

    public AgentThreadController GetOrCreate(IAgentWorkspaceHost host, Guid threadId)
    {
        lifetime.ThrowIfCancellationRequested();
        if (!_controllers.TryGetValue(threadId, out var controller))
            _controllers.Add(threadId, controller = new(host, this, threadId));
        return controller;
    }

    public AgentThreadController? Find(Guid threadId) => _controllers.GetValueOrDefault(threadId);

    public bool HasStateToLeave => _sessions.Count > 0 || _liveDrafts.Count > 0
        || _controllers.Values.Any(controller => controller.QueuedMessages.Count > 0);
    public bool HasScheduledMessages => _controllers.Values.Any(controller => controller.HasScheduledMessages);

    // Whether the project's sessions are closing, so no agent should go on in it by itself.
    public bool IsLeaving { get; private set; }

    // The folder holding the drafts of the project, when it can be told without waiting for a lock.
    public string? DraftStorageDirectory => drafts.ProjectDirectoryIfKnown(path);

    public Task PendingDraftWrites => _draftWrites;

    public void TrackSession(AgentRuntimeManager runtime, Guid threadId) => _sessions[threadId] = runtime;

    public void Leave(string reason)
    {
        IsLeaving = true;
        NotifyProjectState();
        _leaving = ObserveMetadataWorkAsync(LeaveCoreAsync(reason));
    }

    private void NotifyProjectState()
    {
        foreach (var controller in _controllers.Values)
            controller.NotifyProjectState();
        LeavingStateChanged?.Invoke();
    }

    private async Task LeaveCoreAsync(string reason)
    {
        try
        {
            FlushingDrafts?.Invoke();
            var recovery = Task.WhenAll(_controllers.Values.ToArray().Select(controller => controller.RecoverQueueAsync(reason)));
            await Task.WhenAll(recovery, CloseSessionsAsync());
            await _draftWrites;
            // Once the project has left this window, none of its copies here is a source for the drafts any more.
            foreach (string key in _liveDrafts.Keys.ToArray())
                RetireEdit(key);
        }
        finally
        {
            IsLeaving = false;
            NotifyProjectState();
        }
    }

    // Each closes once its running turn has ended.
    private Task CloseSessionsAsync()
    {
        KeyValuePair<Guid, AgentRuntimeManager>[] sessions = [.. _sessions];
        _sessions.Clear();
        return Task.WhenAll(sessions.Select(session => session.Value.CloseSessionAsync(path, session.Key)));
    }

    public void AttachEditor(IEditorContext editor)
    {
        _editors.Add((editor, AgentQueuedMessage.SceneOf(editor)));
        ResolveQueuedEditors();
    }

    public void DetachEditor(IEditorContext editor)
    {
        int index = _editors.FindIndex(entry => ReferenceEquals(entry.Editor, editor));
        if (index >= 0)
            _editors.RemoveAt(index);
        ResolveQueuedEditors();
    }

    // The editor of the newest open Agent tab of the project, if any.
    public IEditorContext? NewestEditor => _editors.Count > 0 ? _editors[^1].Editor : null;

    // An open tab's editor of the scene (AgentQueuedMessage.SceneOf), or else of any.
    public IEditorContext? EditorOf(object? scene)
        => (scene is null ? null : _editors.FindLast(entry => Equals(entry.Scene, scene)).Editor) ?? NewestEditor;

    // A message keeps its editor while a tab shows it; otherwise it takes an open tab of its scene, then the newest open tab.
    public IEditorContext? ResolveEditor(AgentQueuedMessage message)
    {
        if (_editors.Exists(entry => ReferenceEquals(entry.Editor, message.Editor)))
            return message.Editor;
        return EditorOf(message.Scene) ?? message.Editor;
    }

    private void ResolveQueuedEditors()
    {
        foreach (var controller in _controllers.Values)
            controller.ResolveQueuedEditors();
    }

    // Lets the hub recompute whether the project is at work, without telling the tabs that a thread changed.
    public void NotifyRunningChanged() => onRunningChanged();

    public void PublishState(Guid threadId)
    {
        NotifyRunningChanged();
        StateChanged?.Invoke(threadId);
    }

    public void PublishMetadata(AgentThreadMetadata thread)
    {
        Find(thread.Id)?.UpdateTitle(thread.Title);
        MetadataChanged?.Invoke(thread.Id, thread);
    }

    // Whether the thread is being given a new title.
    public bool IsNaming(Guid threadId) => _naming.Contains(threadId);

    public async Task RegenerateTitleAsync(AgentRuntimeManager runtime, Guid threadId, AgentProviderDescriptor provider)
    {
        if (!_naming.Add(threadId))
            return;
        StateChanged?.Invoke(threadId);
        try
        {
            PublishMetadata(await runtime.RegenerateTitleAsync(path, threadId, provider, lifetime));
        }
        finally
        {
            _naming.Remove(threadId);
            StateChanged?.Invoke(threadId);
        }
    }

    public void AttachViewer(Guid threadId) => _viewers[threadId] = _viewers.GetValueOrDefault(threadId) + 1;

    public void DetachViewer(Guid threadId)
    {
        if (_viewers.GetValueOrDefault(threadId) is > 1 and var count)
            _viewers[threadId] = count - 1;
        else
            _viewers.Remove(threadId);
    }

    public void ShowController(Guid threadId) => _shown[threadId] = _shown.GetValueOrDefault(threadId) + 1;

    public void HideController(Guid threadId)
    {
        if (_shown.GetValueOrDefault(threadId) is > 1 and var count)
            _shown[threadId] = count - 1;
        else
            _shown.Remove(threadId);
        ReleaseIfIdle(threadId);
    }

    public void ReleaseIfIdle(Guid threadId)
    {
        if (_shown.ContainsKey(threadId) || !_controllers.TryGetValue(threadId, out var controller) || !controller.IsIdle)
            return;
        _controllers.Remove(threadId);
        TrackMetadataWork(controller.ShutdownAsync());
    }

    public void NotifyActivity(IAgentWorkspaceHost host, IEditorContext? editor, Guid threadId, string title,
        DateTimeOffset timestamp, AgentThreadNotificationKind kind)
    {
        bool viewed = _viewers.ContainsKey(threadId);
        ActivityChanged?.Invoke(threadId, timestamp, viewed ? timestamp : null);
        ActivityNotified?.Invoke(threadId);
        if (viewed)
        {
            _ = MarkReadAsync(host.Runtime, threadId, lifetime, timestamp);
            return;
        }

        if (!host.EnableNotifications || lifetime.IsCancellationRequested)
            return;

        try
        {
            // The main window shows it for a turn without an editor, as when the agent goes on by itself after its tab closed.
            if ((editor?.GetService<INotificationService>() ?? host.WindowNotifications) is { } notifications)
            {
                switch (kind)
                {
                    case AgentThreadNotificationKind.Approval:
                        notifications.ShowWarning(AgentStrings.NotificationApproval, title);
                        break;
                    case AgentThreadNotificationKind.Question:
                        notifications.ShowWarning(AgentStrings.NotificationQuestion, title);
                        break;
                    case AgentThreadNotificationKind.Completed:
                        notifications.ShowInformation(AgentStrings.NotificationCompleted, title);
                        break;
                    case AgentThreadNotificationKind.Failed:
                        notifications.ShowError(AgentStrings.TurnFailed, title);
                        break;
                }
            }
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogDebug(ex, "Could not show an agent notification.");
        }

        if (host.EnableNotificationSound && soundPlayer is not null)
            _ = PlaySoundAsync(soundPlayer);
    }

    private async Task PlaySoundAsync(IAgentNotificationSoundPlayer player)
    {
        try
        {
            await player.PlayAsync(lifetime).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogDebug(ex, "Could not play an agent notification sound.");
        }
    }

    public Task MarkReadAsync(
        AgentRuntimeManager runtime, Guid threadId, CancellationToken cancellationToken, DateTimeOffset? observedThrough = null)
    {
        Task work = MarkReadCoreAsync(runtime, threadId, cancellationToken, observedThrough);
        TrackMetadataWork(work);
        return work;
    }

    public void TrackMetadataWork(Task work)
    {
        var observed = ObserveMetadataWorkAsync(work);
        _metadataWork = _metadataWork.IsCompletedSuccessfully ? observed : Task.WhenAll(_metadataWork, observed);
    }

    private static async Task ObserveMetadataWorkAsync(Task pending)
    {
        try
        {
            await pending.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "An agent thread metadata operation failed.");
        }
    }

    private async Task MarkReadCoreAsync(
        AgentRuntimeManager runtime, Guid threadId, CancellationToken cancellationToken, DateTimeOffset? observedThrough)
    {
        try
        {
            var thread = await runtime.MarkReadAsync(path, threadId, cancellationToken, observedThrough);
            ActivityChanged?.Invoke(threadId, thread.LastActivityAt, thread.LastReadAt);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (KeyNotFoundException) when (!_controllers.ContainsKey(threadId))
        {
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not mark agent thread {ThreadId} as read.", threadId);
        }
    }

    public async Task RemoveAsync(Guid threadId)
    {
        if (_controllers.Remove(threadId, out var controller))
        {
            await controller.ShutdownAsync();
            NotifyRunningChanged();
        }
        _unwritten.Remove(AgentDraftStore.Key(threadId));
        _liveDrafts.Remove(AgentDraftStore.Key(threadId));
        MetadataChanged?.Invoke(threadId, null);
        await QueueDraftWrite(() => drafts.DeleteAsync(path, threadId));
    }

    public static bool IsNewThreadDraftKey(string? key) =>
        key == AgentDraftStore.DefaultDraftKey
        || (key is not null
            && key.StartsWith(AgentDraftStore.DefaultDraftKey + ":", StringComparison.Ordinal)
            && Guid.TryParse(key.AsSpan(AgentDraftStore.DefaultDraftKey.Length + 1), out _));

    public string ClaimNewThreadDraftKey(object owner, string? preferredKey = null)
    {
        string candidate = IsNewThreadDraftKey(preferredKey) ? preferredKey! : AgentDraftStore.DefaultDraftKey;
        if (!_draftSlotOwners.TryGetValue(candidate, out var existing) || ReferenceEquals(existing, owner))
        {
            _draftSlotOwners[candidate] = owner;
            return candidate;
        }

        string unique = $"{AgentDraftStore.DefaultDraftKey}:{Guid.NewGuid():D}";
        _draftSlotOwners[unique] = owner;
        return unique;
    }

    public void ReleaseNewThreadDraftKey(string? draftKey, object owner)
    {
        if (draftKey is not null
            && _draftSlotOwners.TryGetValue(draftKey, out var existing)
            && ReferenceEquals(existing, owner))
        {
            _draftSlotOwners.Remove(draftKey);
            if (draftKey != AgentDraftStore.DefaultDraftKey
                && _liveDrafts.TryGetValue(draftKey, out var live)
                && live.Draft is null)
                _liveDrafts.Remove(draftKey);
        }
    }

    // Whether a draft published in this session still lists the file, which deleting it would break (#4930).
    public bool DraftsList(string path)
        => _liveDrafts.Values.Concat(UnwrittenEdits())
            .Any(edit => edit.Draft?.GetFilePaths().Contains(path, AgentThreadSessionHub.PathComparer) == true);

    public void PublishDraft(string draftKey, AgentDraft? draft, object? source = null, long baseVersion = 0)
    {
        if (_liveDrafts.TryGetValue(draftKey, out var previous) && previous.Save is { IsCompletedSuccessfully: false })
            RememberUnwritten(draftKey, previous);
        long version = AgentDraftStore.NextVersion();
        _liveDrafts[draftKey] = new(draft, version, baseVersion);
        DraftChanged?.Invoke(draftKey, draft, source, version);
    }

    public Task<AgentDraftEntry> LoadDraftAsync(Guid? threadId, CancellationToken cancellationToken)
        => LoadDraftByKeyAsync(AgentDraftStore.Key(threadId), cancellationToken);

    public async Task<AgentDraftEntry> LoadDraftByKeyAsync(string draftKey, CancellationToken cancellationToken)
        => (await LoadDraftVersionedAsync(draftKey, cancellationToken)).Entry;

    // The draft and the version of the state it is based on: its own unsaved edit, or else the file.
    internal async Task<(AgentDraftEntry Entry, long Version)> LoadDraftVersionedAsync(string draftKey, CancellationToken cancellationToken)
    {
        await _leaving.WaitAsync(cancellationToken);
        await DraftWritesSharingStorageOf(this).WaitAsync(cancellationToken);
        var (entry, savedVersion) = await drafts.LoadVersionedAsync(path, draftKey, cancellationToken);
        var edit = _liveDrafts.GetValueOrDefault(draftKey)
            ?? UnwrittenEdits(draftKey)?.LastOrDefault(candidate => !candidate.Attempt.Superseded);
        return edit is not null && !edit.Attempt.Superseded && edit.Version > savedVersion
            ? (entry with { Draft = edit.Draft }, edit.Version)
            : (entry, savedVersion);
    }

    // What the projects that share the draft storage are still writing, such as the messages of a project that has just
    // left it, or the last edit of a tab that has closed, is part of a draft. When the storage of a project cannot be
    // told without a wait, its writes are waited for too, so that no newer text is missed.
    private static Task DraftWritesSharingStorageOf(AgentProjectThreadSessions target)
    {
        string? directory = target.DraftStorageDirectory;
        return Task.WhenAll(AgentThreadSessionHub.ProjectsOfEveryWindow()
            .Where(project => directory is null
                || project.DraftStorageDirectory is not { } other
                || AgentThreadSessionHub.PathComparer.Equals(other, directory))
            .Select(project => project.PendingDraftWrites));
    }

    public Task SaveDraftByKeyAsync(string draftKey, AgentDraft? draft, object? source = null, long baseVersion = 0)
    {
        PublishDraft(draftKey, draft, source, baseVersion);
        var edit = _liveDrafts[draftKey];
        return edit.Save = QueueDraftWrite(() => drafts.SaveEditAsync(path, draftKey, edit.Attempt));
    }

    // A save that finished while another draft write was queued, such as the prompt history, does not outrun it.
    internal async Task WaitForDraftWritesAsync()
    {
        Task pending = _draftWrites;
        while (true)
        {
            await pending;
            if (ReferenceEquals(pending, _draftWrites))
                return;
            pending = _draftWrites;
        }
    }

    public int RecoveriesOf(string draftKey) => _recoveries.GetValueOrDefault(draftKey);

    // Puts messages that were never sent back into the draft of their thread, ahead of what it holds, and into the tabs
    // that show it in any window. False when the draft could not be written, so the messages stay queued.
    internal async Task<bool> RecoverDraftAsync(Guid threadId, IReadOnlyList<AgentQueuedMessage> queue, AgentDraft? predecessors)
    {
        string key = AgentDraftStore.Key(threadId);
        AgentDraft[] messages = [.. queue.Select(AgentDraftRecovery.ToDraft)];
        // What the open tabs have not written yet belongs to the draft too.
        var projects = AgentThreadSessionHub.ProjectsOfEveryWindow();
        foreach (var project in projects)
        {
            if (project._liveDrafts.GetValueOrDefault(key) is { Save: null })
                project.FlushingDrafts?.Invoke();
        }
        var before = projects.ToDictionary(project => project, project => project._liveDrafts.GetValueOrDefault(key));
        AgentDraft Merge(AgentDraft? draft) => AgentDraftRecovery.Join(messages, draft, predecessors);
        Task earlier = DraftWritesSharingStorageOf(this);
        AgentDraft? saved = null;
        long savedVersion = 0;
        try
        {
            // Queued at once, so that no place reads the draft before the messages are in it. The file is read and written
            // in one step, so that a draft that another window saved meanwhile stays.
            await QueueDraftWrite(async () =>
            {
                await earlier.ConfigureAwait(false);
                (saved, savedVersion) = await drafts.UpdateByKeyAsync(path, key, Merge)
                    .ConfigureAwait(false);
            });
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "Could not put unsent messages into the draft of thread {ThreadId}.", threadId);
            return false;
        }

        bool savedEverything = true;
        var targets = projects.Concat(AgentThreadSessionHub.ProjectsOfEveryWindow()).Distinct().ToArray();
        // An edit made while the recovery ran is saved first, so that tabs that did not change read what the file holds
        // after it, including an edit of another project with the same Id.
        HashSet<AgentProjectThreadSessions> changed = [];
        foreach (var project in targets)
        {
            if (!project.HasChangedEdit(key, before.GetValueOrDefault(project)))
                continue;
            changed.Add(project);
            savedEverything &= await project.ShowChangedRecoveredAsync(key, Merge, savedVersion);
        }
        foreach (var project in targets)
        {
            if (!changed.Contains(project))
                savedEverything &= await project.ShowRecoveredAsync(key, before.GetValueOrDefault(project), Merge, saved, savedVersion);
        }
        if (!savedEverything)
            DraftWriteFailed = true;
        return true;
    }

    private bool HasChangedEdit(string draftKey, Edit? before)
        => _liveDrafts.TryGetValue(draftKey, out var edit) && edit != before;

    // The locked update already includes every successful save up to the snapshot and the newest failed edit as its base.
    // Only an edit published while that update was running can still replace it. The identity of an edit also
    // distinguishes successive clears. Its save is waited for, so a quit and the attachment sweep wait for it too.
    private async Task<bool> ShowChangedRecoveredAsync(string draftKey, Func<AgentDraft?, AgentDraft> merge, long recoveredVersion)
    {
        _recoveries[draftKey] = RecoveriesOf(draftKey) + 1;
        return await SaveChangedEditAsync(draftKey, merge, recoveredVersion);
    }

    // The locked update already includes every successful save up to the snapshot and the newest failed edit as its base.
    // An edit published during the update is merged unless its composer already read the recovered draft, and its save is
    // waited for, so that a quit and the attachment sweep wait for it too.
    private async Task<bool> ShowRecoveredAsync(
        string draftKey, Edit? before, Func<AgentDraft?, AgentDraft> merge, AgentDraft? saved, long recoveredVersion)
    {
        _recoveries[draftKey] = RecoveriesOf(draftKey) + 1;
        if (HasChangedEdit(draftKey, before))
            return await SaveChangedEditAsync(draftKey, merge, recoveredVersion);
        await DraftWritesSharingStorageOf(this);
        if (HasChangedEdit(draftKey, before))
            return await SaveChangedEditAsync(draftKey, merge, recoveredVersion);
        // Read the file after the writes that share its storage, as another project with the same Id may have saved.
        AgentDraft? shown = saved;
        long version = recoveredVersion;
        try
        {
            var loaded = await drafts.LoadVersionedAsync(path, draftKey, CancellationToken.None);
            shown = loaded.Entry.Draft;
            version = loaded.Version;
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "Could not read an agent draft after the recovery.");
        }
        if (HasChangedEdit(draftKey, before))
            return await SaveChangedEditAsync(draftKey, merge, recoveredVersion);
        RetireEdit(draftKey);
        DraftChanged?.Invoke(draftKey, shown, null, version);
        return true;
    }

    private async Task<bool> SaveChangedEditAsync(string draftKey, Func<AgentDraft?, AgentDraft> merge, long recoveredVersion)
    {
        if (!_liveDrafts.TryGetValue(draftKey, out var edit))
            return true;
        bool hasRecovered = edit.BaseVersion >= recoveredVersion;
        Task save = SaveDraftByKeyAsync(draftKey, hasRecovered ? edit.Draft : merge(edit.Draft), null,
            hasRecovered ? edit.BaseVersion : recoveredVersion);
        await _draftWrites;
        return save is not { IsFaulted: true };
    }

    private void RetireEdit(string key)
    {
        if (_liveDrafts.Remove(key, out var edit) && edit.Save is { IsFaulted: true })
            RememberUnwritten(key, edit);
    }

    private void RememberUnwritten(string key, Edit edit)
    {
        if (!_unwritten.TryGetValue(key, out var edits))
            _unwritten[key] = edits = [];
        else
            edits.RemoveAll(candidate => candidate.Save is { IsCompletedSuccessfully: true });
        edits.Add(edit);
    }

    private List<Edit>? UnwrittenEdits(string key)
    {
        if (!_unwritten.TryGetValue(key, out var edits))
            return null;
        edits.RemoveAll(edit => edit.Save is { IsCompletedSuccessfully: true });
        if (edits.Count == 0)
        {
            _unwritten.Remove(key);
            return null;
        }
        return edits;
    }

    private IEnumerable<Edit> UnwrittenEdits()
    {
        foreach (string key in _unwritten.Keys.ToArray())
        {
            if (UnwrittenEdits(key) is { } edits)
            {
                foreach (Edit edit in edits)
                    yield return edit;
            }
        }
    }

    public void RecordPrompt(Guid threadId, string prompt) =>
        _ = QueueDraftWrite(() => drafts.RecordPromptAsync(path, threadId, prompt));

    public void SeedHistory(Guid threadId, IReadOnlyList<string> history) =>
        _ = QueueDraftWrite(() => drafts.SeedHistoryAsync(path, threadId, history));

    public async Task ShutdownAsync()
    {
        await _leaving;
        FlushingDrafts?.Invoke();
        var controllers = _controllers.Values.ToArray();
        await Task.WhenAll(controllers.Select(controller => controller.RecoverQueueAsync(null)));
        await Task.WhenAll(controllers.Select(controller => controller.ShutdownAsync()));
        await ObserveMetadataWorkAsync(CloseSessionsAsync());
        await _metadataWork;
        await _draftWrites;
        _controllers.Clear();
    }

    private Task QueueDraftWrite(Func<Task> write)
    {
        var pending = WriteAfterAsync(_draftWrites, write);
        _draftWrites = ObserveWriteAsync(pending);
        return pending;
    }

    private static async Task WriteAfterAsync(Task previous, Func<Task> write)
    {
        await previous.ConfigureAwait(false);
        await write().ConfigureAwait(false);
    }

    public bool DraftWriteFailed { get; private set; }

    private async Task ObserveWriteAsync(Task pending)
    {
        try
        {
            await pending.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DraftWriteFailed = true;
            s_logger.LogWarning(ex, "Could not save agent drafts or prompt history.");
        }
    }
}
