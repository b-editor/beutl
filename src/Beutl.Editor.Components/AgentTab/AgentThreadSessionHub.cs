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
        string path = Normalize(projectPath);
        if (!_projects.TryGetValue(path, out var project))
            _projects.Add(path, project = new(path, _drafts, _lifetime.Token, soundPlayer, NotifyRunningChanged, ShowDraftElsewhere));
        return project;
    }

    private static string Normalize(string projectPath) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));

    // An agent of the project renamed it, and the project is not open again yet. Its threads go on under the new name, where the tabs
    // of the reopened project find the turns that run. Called before the transition of the rename ends.
    public void FollowRename(string projectPath, string renamedPath)
    {
        if (_lifetime.IsCancellationRequested)
            return;

        string path = Normalize(projectPath), renamed = Normalize(renamedPath);
        if (!_projects.TryGetValue(path, out var project) || project.IsLeaving)
            return;
        // What is left of another project that had the new name gives way, unless it is still at work.
        if (_projects.TryGetValue(renamed, out var other) && other != project)
        {
            if (other.HasWork)
                return;
            other.TrackMetadataWork(other.ShutdownAsync());
        }

        _projects.Remove(path);
        _projects[renamed] = project;
        project.MoveTo(renamed);
        // The lease moves to the session of the new name, which is taken before the project is open again.
        if (_projectActivities.Remove(path, out IDisposable? before))
            before.Dispose();
        UpdateProjectActivities();
    }

    // Files of the project or of its scenes have moved, and the messages that wait for those scenes or name those files follow them.
    // Called before the project opens again.
    public void MoveScenes(string projectPath, Func<string, string?> map)
    {
        if (_projects.TryGetValue(Normalize(projectPath), out var project))
            project.MoveScenes(map);
    }

    public AgentMovedFiles? MovedFilesOf(string projectPath)
        => _projects.TryGetValue(Normalize(projectPath), out var project) ? project.MovedFiles : null;

    // Whether the project is closed for a moment while an agent renames it or one of its scenes. No turn starts meanwhile.
    // findSceneEditor gives, once the project is open again, an editor of the scene with a file, with or without an Agent tab. Exists
    // is false when the project has no such scene any more.
    public void SetReopening(string projectPath, bool reopening, Func<Uri, (bool Exists, IEditorContext? Editor)>? findSceneEditor = null)
    {
        if (!_projects.TryGetValue(Normalize(projectPath), out var project))
            return;
        if (reopening)
            project.BeginReopening(findSceneEditor);
        else
            project.EndReopening();
    }

    public bool IsUsageNoticeClosed(string key) => _closedUsageNotices.Contains(key);

    public void CloseUsageNotice(string key)
    {
        if (_closedUsageNotices.Add(key))
            UsageNoticeClosed?.Invoke();
    }

    // Stops the running turns of each project that isLoaded no longer finds in the window, as one the user closed, moved to
    // another window or renamed, and leaves reason in their threads. Their queued messages go into the drafts of their threads,
    // which follow the project. The provider sessions of its threads end too, with the commands in their background.
    public void StopTurnsOfProjectsNotLoaded(Func<string, bool> isLoaded, string reason)
    {
        if (_lifetime.IsCancellationRequested)
            return;

        foreach ((string path, AgentProjectThreadSessions project) in _projects.ToArray())
        {
            if (project.HasSomethingToLeave && !project.IsReopening && !isLoaded(path))
                project.Leave(reason);
        }
    }

    // A renamed project can be open again by its new name before it has left the old one.
    private void ShowDraftElsewhere(AgentProjectThreadSessions from, string draftKey, AgentDraft draft)
    {
        foreach (AgentProjectThreadSessions project in _projects.Values.ToArray())
        {
            if (project != from && _drafts.IsSameProject(project.ProjectPath, from.ProjectPath))
                project.ShowDraft(draftKey, draft);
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
    IAgentNotificationSoundPlayer? soundPlayer, Action onRunningChanged, Action<AgentProjectThreadSessions, string, AgentDraft> onDraftKept)
{
    private static readonly ILogger s_logger = Log.CreateLogger<AgentProjectThreadSessions>();
    private readonly Dictionary<Guid, AgentThreadController> _controllers = [];
    // The threads that ran here, whose provider sessions may still be open: each has a process that works in the project's
    // folder.
    private readonly Dictionary<Guid, IAgentRuntime> _sessions = [];
    private readonly Dictionary<Guid, int> _viewers = [];
    // The tabs that show each controller. An idle controller that no tab shows is released, so its transcript can go.
    private readonly Dictionary<Guid, int> _shown = [];
    private readonly Dictionary<string, AgentDraft?> _liveDrafts = [];
    private readonly Dictionary<string, object> _draftSlotOwners = [];
    private readonly HashSet<Guid> _naming = [];
    // The editors of the project's open Agent tabs and their scenes, oldest first. Queued messages run in one of them.
    private readonly List<(IEditorContext Editor, object? Scene)> _editors = [];
    private Task _draftWrites = Task.CompletedTask;
    private Task _metadataWork = Task.CompletedTask;

    // Where the provider session of each thread opened, when that was before the project was renamed.
    private readonly Dictionary<Guid, string> _sessionPaths = [];

    public string ProjectPath => path;
    public AgentMovedFiles MovedFiles { get; } = new();
    public CancellationToken Lifetime => lifetime;
    public int RunningCount => _controllers.Values.Count(controller => controller.IsRunning);
    public bool HasWork => _controllers.Values.Any(controller =>
        controller.IsRunning || controller.HasBackgroundWork || controller.HasScheduledMessages);
    public event Action<Guid>? StateChanged;
    public event Action<Guid, AgentThreadMetadata?>? MetadataChanged;
    public event Action<Guid, DateTimeOffset?, DateTimeOffset?>? ActivityChanged;
    public event Action<Guid>? ActivityNotified;
    public event Action<string, AgentDraft?, object?>? DraftChanged;
    public event Action? FlushingDrafts;

    public AgentThreadController GetOrCreate(IAgentWorkspaceHost host, Guid threadId)
    {
        lifetime.ThrowIfCancellationRequested();
        if (!_controllers.TryGetValue(threadId, out var controller))
            _controllers.Add(threadId, controller = new(host, this, threadId));
        return controller;
    }

    public AgentThreadController? Find(Guid threadId) => _controllers.GetValueOrDefault(threadId);

    public bool HasSessions => _sessions.Count > 0;
    public bool HasSomethingToLeave => HasSessions || HasQueuedMessages || _liveDrafts.Count > 0;
    public bool HasScheduledMessages => _controllers.Values.Any(controller => controller.HasScheduledMessages);
    public bool HasQueuedMessages => _controllers.Values.Any(controller => controller.QueuedMessages.Count > 0);

    // Takes the place of other sessions of the project. The messages that wait in their threads go on waiting in these ones, but for those
    // of a thread that is gone. threads are the ones that there are.
    public async Task TakeOverAsync(
        IAgentWorkspaceHost host, AgentProjectThreadSessions before, IReadOnlyList<AgentThreadMetadata> threads, CancellationToken cancellationToken)
    {
        // Each has to know first of the turn that runs in its thread.
        foreach (var thread in threads.Where(thread => before.Find(thread.Id) is { QueuedMessages.Count: > 0 }))
            await GetOrCreate(host, thread.Id).LoadAsync(thread, cancellationToken);
        // Nothing is waited for from here on, so that no message is sent by both.
        foreach (var thread in threads)
        {
            if (before.Find(thread.Id) is { QueuedMessages.Count: > 0 } controller)
                GetOrCreate(host, thread.Id).TakeOver(controller);
        }
    }

    // Whether the project's sessions are closing, so no agent should go on in it by itself.
    public bool IsLeaving { get; private set; }

    public bool IsReopening => _reopened is not null;
    private TaskCompletionSource? _reopened;
    private Func<Uri, (bool Exists, IEditorContext? Editor)>? _findSceneEditor;

    // Completes when the project is open again, and its tabs are back.
    public Task Reopened => _reopened?.Task ?? Task.CompletedTask;

    public void BeginReopening(Func<Uri, (bool Exists, IEditorContext? Editor)>? findSceneEditor)
    {
        _findSceneEditor = findSceneEditor ?? _findSceneEditor;
        _reopened ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (AgentThreadController controller in _controllers.Values)
            controller.KeepScenes();
    }

    public void EndReopening()
    {
        TaskCompletionSource? reopened = _reopened;
        _reopened = null;
        ResolveQueuedEditors();
        reopened?.TrySetResult();
    }

    public void MoveTo(string renamed)
    {
        foreach (Guid threadId in _sessions.Keys)
            _sessionPaths.TryAdd(threadId, path);
        path = renamed;
        // The editors of the old name have closed. A message waits for the one of its scene under the new name.
        foreach (AgentThreadController controller in _controllers.Values)
        {
            controller.ForgetEditors();
            controller.FollowProject();
        }
    }

    public void MoveScenes(Func<string, string?> map)
    {
        MovedFiles.Add(map);
        foreach (AgentThreadController controller in _controllers.Values)
        {
            controller.KeepScenes();
            controller.MoveScenes(map);
        }
        // Each draft follows each move once. The writes run in the order of the moves, after those of the drafts known here.
        AgentMovedFiles move = AgentMovedFiles.OfOneMove(map);
        foreach ((string key, AgentDraft? draft) in _liveDrafts.ToArray())
        {
            if (move.Move(draft) is { } moved && !ReferenceEquals(moved, draft))
                _ = SaveDraftByKeyAsync(key, moved);
        }

        // Those of earlier sessions are only on disk.
        HashSet<string> known = [.. _liveDrafts.Keys];
        _ = QueueDraftWrite(() => drafts.UpdateAllAsync(path, (key, draft) => known.Contains(key) ? draft : move.Move(draft)!));
    }

    public void TrackSession(IAgentRuntime runtime, Guid threadId)
    {
        _sessions[threadId] = runtime;
        _sessionPaths.Remove(threadId);
    }

    // Whether the provider session of the thread still works in the folder that the project had before it was renamed.
    public bool HasSessionBeforeRename(Guid threadId) => _sessionPaths.ContainsKey(threadId);

    // That session ends with its turn, so that the next turn opens one in the new folder. It counts as open until it has closed.
    public async Task EndSessionBeforeRenameAsync(Guid threadId)
    {
        if (!_sessionPaths.TryGetValue(threadId, out string? before) || !_sessions.TryGetValue(threadId, out IAgentRuntime? runtime))
            return;
        Task closing = ObserveMetadataWorkAsync(runtime.CloseSessionAsync(before, threadId));
        TrackMetadataWork(closing);
        await closing;
        _sessionPaths.Remove(threadId);
        _sessions.Remove(threadId);
    }

    public void Leave(string reason)
    {
        FlushingDrafts?.Invoke();
        var stopping = new List<Task>();
        foreach (AgentThreadController controller in _controllers.Values.ToArray())
        {
            controller.CancelSchedule();
            if (controller.IsRunning)
                stopping.Add(controller.StopAndWaitAsync(reason));
        }
        IsLeaving = true;
        TrackMetadataWork(LeaveCoreAsync(stopping));
    }

    private async Task LeaveCoreAsync(List<Task> stopping)
    {
        try
        {
            // A message that the agent did not get goes back into the queue.
            await Task.WhenAll(stopping);
            foreach ((Guid threadId, AgentThreadController controller) in _controllers.ToArray())
            {
                if (controller.QueuedMessages.Count > 0)
                    await ObserveMetadataWorkAsync(KeepInDraftAsync(threadId, controller.TakeQueue));
            }
            await ForgetDraftsAsync();
            await CloseSessionsAsync();
        }
        finally
        {
            IsLeaving = false;
        }
    }

    // Another window can write them from now on. One that could not be saved stays.
    private async Task ForgetDraftsAsync()
    {
        KeyValuePair<string, AgentDraft?>[] known = [.. _liveDrafts];
        await _draftWrites;
        if (DraftWriteFailed)
            return;
        foreach ((string key, AgentDraft? draft) in known)
        {
            if (_liveDrafts.TryGetValue(key, out AgentDraft? now) && ReferenceEquals(now, draft))
                _liveDrafts.Remove(key);
        }
    }

    // The messages that nobody has sent are in the composer the next time.
    private async Task KeepInDraftAsync(Guid threadId, Func<IReadOnlyList<AgentQueuedMessage>> take)
    {
        string key = AgentDraftStore.Key(threadId);
        AgentDraft? draft = _liveDrafts.TryGetValue(key, out AgentDraft? live) ? live
            : (await LoadDraftByKeyAsync(key, CancellationToken.None)).Draft;
        // Only now, as they stay in the queue when the draft cannot be read.
        AgentDraft joined = AgentQueuedMessage.Join(take(), draft);
        await SaveDraftByKeyAsync(key, joined);
        onDraftKept(this, key, joined);
    }

    // Unless something was written here meanwhile.
    public void ShowDraft(string draftKey, AgentDraft draft)
    {
        if (!_liveDrafts.ContainsKey(draftKey))
            DraftChanged?.Invoke(draftKey, draft, null);
    }

    // Each closes once its running turn has ended.
    private Task CloseSessionsAsync()
    {
        Task closing = Task.WhenAll(_sessions.ToArray().Select(session =>
            session.Value.CloseSessionAsync(_sessionPaths.GetValueOrDefault(session.Key, path), session.Key)));
        _sessions.Clear();
        _sessionPaths.Clear();
        return closing;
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
    public IEditorContext? EditorOf(object? scene) => EditorOfScene(scene) ?? NewestEditor;

    private IEditorContext? EditorOfScene(object? scene)
        => scene is null ? null : _editors.FindLast(entry => Equals(entry.Scene, scene)).Editor;

    // A message keeps its editor while a tab shows it; otherwise it takes an open tab of its scene, then the newest open tab. That one
    // gives way when a tab of the message's scene opens. A message that keeps its scene takes no other one's.
    public IEditorContext? ResolveEditor(AgentQueuedMessage message)
    {
        bool attached = _editors.Exists(entry => ReferenceEquals(entry.Editor, message.Editor));
        if (attached && (message.Scene is null || Equals(AgentQueuedMessage.SceneOf(message.Editor!), message.Scene)))
            return message.Editor;
        if (EditorOfScene(message.Scene) is { } own)
            return own;
        if (message.KeepsScene)
            return null;
        return attached ? message.Editor : NewestEditor ?? message.Editor;
    }

    // The editor that a message is sent in. For one that keeps its scene, that is an editor of the scene also without an Agent tab.
    // Throws when the scene is there and has no editor to give.
    public IEditorContext? EditorToSend(AgentQueuedMessage message)
    {
        IEditorContext? editor = ResolveEditor(message);
        if (editor is not null || !message.KeepsScene)
            return editor;

        (bool exists, IEditorContext? found) = message.Scene is Uri file && _findSceneEditor is { } find ? find(file) : (false, null);
        if (exists)
            return found ?? throw new InvalidOperationException(AgentStrings.EditorUnavailable);
        message.ReleaseScene();
        return ResolveEditor(message);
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

    public async Task RegenerateTitleAsync(IAgentRuntime runtime, Guid threadId, AgentProviderDescriptor provider)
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
        IAgentRuntime runtime, Guid threadId, CancellationToken cancellationToken, DateTimeOffset? observedThrough = null)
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
        IAgentRuntime runtime, Guid threadId, CancellationToken cancellationToken, DateTimeOffset? observedThrough)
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
                && live is null)
                _liveDrafts.Remove(draftKey);
        }
    }

    // Whether a draft published in this session still lists the file, which deleting it would break (#4930).
    public bool DraftsList(string path)
        => _liveDrafts.Values.Any(draft => draft?.GetFilePaths().Contains(path, AgentThreadSessionHub.PathComparer) == true);

    public void PublishDraft(string draftKey, AgentDraft? draft, object? source = null)
    {
        _liveDrafts[draftKey] = draft;
        DraftChanged?.Invoke(draftKey, draft, source);
    }

    public Task<AgentDraftEntry> LoadDraftAsync(Guid? threadId, CancellationToken cancellationToken)
        => LoadDraftByKeyAsync(AgentDraftStore.Key(threadId), cancellationToken);

    public async Task<AgentDraftEntry> LoadDraftByKeyAsync(string draftKey, CancellationToken cancellationToken)
    {
        await _draftWrites.WaitAsync(cancellationToken);
        var entry = await drafts.LoadByKeyAsync(path, draftKey, cancellationToken);
        if (_liveDrafts.TryGetValue(draftKey, out var live))
            return entry with { Draft = live };
        return MovedFiles.Move(entry.Draft) is { } moved && !ReferenceEquals(moved, entry.Draft) ? entry with { Draft = moved } : entry;
    }

    public Task SaveDraftByKeyAsync(string draftKey, AgentDraft? draft, object? source = null)
    {
        PublishDraft(draftKey, draft, source);
        return QueueDraftWrite(() => drafts.SaveByKeyAsync(path, draftKey, draft));
    }

    public void RecordPrompt(Guid threadId, string prompt) =>
        _ = QueueDraftWrite(() => drafts.RecordPromptAsync(path, threadId, prompt));

    public void SeedHistory(Guid threadId, IReadOnlyList<string> history) =>
        _ = QueueDraftWrite(() => drafts.SeedHistoryAsync(path, threadId, history));

    public async Task ShutdownAsync()
    {
        FlushingDrafts?.Invoke();
        EndReopening();
        await Task.WhenAll(_controllers.ToArray().Select(async entry =>
        {
            if (await entry.Value.ShutdownAsync() is { Count: > 0 } messages)
                await ObserveMetadataWorkAsync(KeepInDraftAsync(entry.Key, () => messages));
        }));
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
