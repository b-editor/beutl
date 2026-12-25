using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Agents;
using Beutl.Logging;
using Beutl.ProjectSystem;
using FluentIcons.Common;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel : AgentBindable, IToolContext
{
    private static readonly ILogger s_logger = Log.CreateLogger<AgentTabViewModel>();
    private readonly IAgentWorkspaceHost _host;
    // Null on the start screen (_startProject).
    private readonly IEditorContext? _editor;
    private readonly string _projectPath;
    private readonly AgentProjectThreadSessions _sessions;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CompositeDisposable _subscriptions = [];
    private readonly ObservableCollection<AgentThreadMetadata> _threads = [];
    private readonly ObservableCollection<AgentAttachment> _attachments = [];
    private string? _sceneName;
    private AgentProviderChoice[] _detectedProviders = [];
    private AgentThreadMetadata? _selectedThread;
    private AgentPermissionChoiceItem _permissionMode;
    private Guid? _restoredThreadId;
    private bool _restoreNewThread;
    private string? _restoredNewThreadDraftKey;
    private string? _newThreadDraftKey;
    private Task? _initialization;
    private AgentThreadController? _controller;
    private TaskCompletionSource? _managementCompletion;
    private bool _disposed;

    public AgentTabViewModel(IAgentWorkspaceHost host, IEditorContext editor, string projectPath)
        : this(host, editor, projectPath, null)
    {
    }

    // The composer of the start screen, where no project is open. Its draft belongs to draftFolder, and what it sends goes to
    // startProject.
    public AgentTabViewModel(
        IAgentWorkspaceHost host, string draftFolder, Func<AgentProjectStart, CancellationToken, Task<bool>> startProject)
        : this(host, null, draftFolder, startProject)
    {
    }

    private AgentTabViewModel(IAgentWorkspaceHost host, IEditorContext? editor, string projectPath,
        Func<AgentProjectStart, CancellationToken, Task<bool>>? startProject)
    {
        _host = host;
        _editor = editor;
        _startProject = startProject;
        _sessions = host.ThreadSessions.ForProject(projectPath);
        if (editor is not null)
            _sessions.AttachEditor(editor);
        _projectPath = _sessions.ProjectPath;
        _permissionMode = PermissionModes.First(item => item.Mode == host.DefaultPermissionMode);
        var scene = editor?.Object as Scene;
        _sceneName = scene?.Name.Value;
        scene?.Name.GetObservable().Subscribe(name => Post(() =>
        {
            _sceneName = name;
            Notify(nameof(SceneContextTooltip));
        })).DisposeWith(_subscriptions);
        Threads = new ReadOnlyObservableCollection<AgentThreadMetadata>(_threads);
        Attachments = new ReadOnlyObservableCollection<AgentAttachment>(_attachments);
        Notes = new ReadOnlyObservableCollection<AgentReviewNoteItem>(_notes);
        Timeline = new ReadOnlyObservableCollection<AgentTimelineItemViewModel>(_timeline);
        _sessions.StateChanged += OnThreadStateChanged;
        _sessions.MetadataChanged += OnThreadMetadataChanged;
        _sessions.ActivityChanged += OnThreadActivityChanged;
        _sessions.ActivityNotified += OnActivityNotified;
        _sessions.DraftChanged += OnDraftChanged;
        _sessions.FlushingDrafts += FlushDraft;
        _draftTimer.Tick += OnDraftTimerTick;
        _providerProbe.DisposeWith(_subscriptions);
        host.RuntimeSettingsChanged += OnRuntimeSettingsChanged;
        host.Runtime.ComposerSuggestionsChanged += OnComposerSuggestionsChanged;
        host.Runtime.UsageLimitsChanged += OnUsageLimitsChanged;
        host.ThreadSessions.UsageNoticeClosed += UpdateUsage;
        host.Runtime.NodeStatusChanged += OnNodeStatusChanged;
        _usageTimer.Tick += (_, _) => UpdateUsage();
        Disposable.Create(() => host.RuntimeSettingsChanged -= OnRuntimeSettingsChanged).DisposeWith(_subscriptions);
        Disposable.Create(() => host.Runtime.ComposerSuggestionsChanged -= OnComposerSuggestionsChanged).DisposeWith(_subscriptions);
        Disposable.Create(() => host.Runtime.UsageLimitsChanged -= OnUsageLimitsChanged).DisposeWith(_subscriptions);
        Disposable.Create(() => host.ThreadSessions.UsageNoticeClosed -= UpdateUsage).DisposeWith(_subscriptions);
        Disposable.Create(() => host.Runtime.NodeStatusChanged -= OnNodeStatusChanged).DisposeWith(_subscriptions);
        UpdateNodeNotice();
        host.FollowLiveMcpEdits.GetObservable().Subscribe(_ => Post(() => Notify(nameof(FollowLiveMcpEdits)))).DisposeWith(_subscriptions);
        IsSelected.Subscribe(OnTabSelectionChanged).DisposeWith(_subscriptions);
        IsSelected.Skip(1).Subscribe(_ => UpdateReviewSession()).DisposeWith(_subscriptions);
        host.TurnHistoryChanged += OnTurnHistoryChanged;
        Disposable.Create(() => host.TurnHistoryChanged -= OnTurnHistoryChanged).DisposeWith(_subscriptions);
        host.RunningOutputs.Subscribe(_ => Post(UpdateExports)).DisposeWith(_subscriptions);
    }

    public ToolTabExtension Extension => AgentTabExtension.Instance;
    public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();
    public IReadOnlyReactiveProperty<string> Header => _header;
    public ReadOnlyObservableCollection<AgentThreadMetadata> Threads { get; }
    public ReadOnlyObservableCollection<AgentTimelineItemViewModel> Timeline { get; }
    public ReadOnlyObservableCollection<AgentAttachment> Attachments { get; }
    public string SceneContextTooltip => string.IsNullOrWhiteSpace(_sceneName)
        ? AgentStrings.SceneContextTooltip
        : $"{_sceneName} · {AgentStrings.SceneContextTooltip}";

    public IReadOnlyList<AgentPermissionChoiceItem> PermissionModes { get; } = AgentPermissionChoiceItem.CreateAll();

    public IReadOnlyList<AgentStarterPrompt> StarterPrompts { get; } =
    [
        new(AgentStrings.StarterReviewFrame, AgentStrings.StarterReviewFramePrompt, Icon.Image),
        new(AgentStrings.StarterSuggestCuts, AgentStrings.StarterSuggestCutsPrompt, Icon.Cut),
        new(AgentStrings.StarterRefineTitle, AgentStrings.StarterRefineTitlePrompt, Icon.TextEditStyle)
    ];

    public AgentThreadMetadata? SelectedThread => _selectedThread;
    public Guid? SelectedThreadId => _selectedThread?.Id;
    public string ThreadTitle => _selectedThread?.Title ?? AgentStrings.NewThread;

    public IReadOnlyList<AgentProviderChoice> Providers
    {
        get;
        private set => Set(ref field, value);
    } = [];

    public AgentProviderChoice? SelectedProvider
    {
        get;
        private set
        {
            var previous = field;
            if (!Set(ref field, value))
                return;
            // Another provider has a sign-in of its own.
            (_signInCheck, _signInDiagnostic) = (null, null);
            Notify(
                nameof(IsLookingForAgents),
                nameof(CanSend),
                nameof(CanRegenerateTitle),
                nameof(ProviderName),
                nameof(ProviderStatusLabel),
                nameof(ModelPickerTooltip));
            UpdateDiagnostic();
            ResetComposerSuggestions();
            UpdateUsage();
            // On the start screen the first one is found after a draft came back, and maybe after the user wrote more.
            if (HasPromptContent && (previous is not null || _hasWritten))
                PrepareToSend();
        }
    }

    // The presets the model picker still offers to set up, with their brand marks.
    public IReadOnlyList<AgentProviderPreset> SetupProviders
    {
        get;
        private set
        {
            if (Set(ref field, value))
                Notify(nameof(HasSetupProviders));
        }
    } = [];

    public bool HasSetupProviders => SetupProviders.Count > 0;

    public string ProviderName => SelectedProvider?.Name ?? AgentStrings.Provider;
    public string ProviderStatusLabel => SelectedProvider is { } provider
        ? $"{provider.Name} · {provider.Availability}" : AgentStrings.NoProvider;

    public AgentPermissionChoiceItem SelectedPermissionMode => _permissionMode;

    public bool FollowLiveMcpEdits
    {
        get => _host.FollowLiveMcpEdits.Value;
        set => _host.FollowLiveMcpEdits.Value = value;
    }

    internal AgentThreadController? Controller => _controller;
    public bool IsRunning => _controller?.IsRunning == true;
    public bool ShowEmptyState => !IsRunning && _timeline.Count == 0;
    public bool CanManage => !_disposed && _managementCompletion is null && !_sessions.Lifetime.IsCancellationRequested;
    public bool CanManageSelected => CanManage && _selectedThread is not null;
    public bool CanDeleteSelected => CanManageSelected && _controller?.CanConfigure == true;
    public bool CanConfigure => CanManage && (_controller?.CanConfigure ?? true);
    public bool CanChooseModel => CanConfigure && SelectedProvider is not null;

    public Task InitializeAsync() => _initialization ??= ManageAsync(async ct =>
    {
        // The start screen has no threads, and does not wait for the agents (LookForAgentsAsync).
        if (StartsProject)
        {
            await LoadThreadAsync(null, ct);
            return;
        }

        var probe = RefreshProvidersAsync();
        var list = _host.Runtime.ListThreadsAsync(_projectPath, ct);
        await Task.WhenAll(probe, list);

        var threads = await list;
        var thread = _restoreNewThread ? null
            : threads.FirstOrDefault(thread => thread.Id == _restoredThreadId) ?? threads.FirstOrDefault(thread => !thread.IsArchived);
        ReplaceThreads(threads);
        await LoadThreadAsync(thread, ct);
    });

    private void ReplaceThreads(IReadOnlyList<AgentThreadMetadata> threads)
    {
        _threads.Clear();
        foreach (var thread in threads)
            _threads.Add(thread);
        UpdateThreadRows();
        StartThreadBodySearch();
    }

    public async Task RefreshThreadsAsync()
    {
        if (!CanManage)
            return;
        var ct = _lifetime.Token;
        var previous = _threads.ToArray();
        try
        {
            var threads = await _host.Runtime.ListThreadsAsync(_projectPath, ct);
            if (!CanManage || !_threads.SequenceEqual(previous) || previous.SequenceEqual(threads))
                return;

            var current = threads.FirstOrDefault(thread => thread.Id == _selectedThread?.Id);
            ReplaceThreads(threads);
            if (current?.Id == _selectedThread?.Id)
                ApplyThread(current, preserveDraft: true);
            else
                await ManageAsync(token => LoadThreadAsync(current, token));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ReportError(ex);
        }
    }

    public Task NewThreadAsync() => ManageAsync(async ct =>
    {
        await LoadThreadAsync(null, ct);
        ReplaceThreads(await _host.Runtime.ListThreadsAsync(_projectPath, ct));
    });

    internal Task SelectThreadAsync(AgentThreadMetadata thread)
        => ManageAsync(ct => LoadThreadAsync(_threads.FirstOrDefault(item => item.Id == thread.Id) ?? thread, ct, markRead: true));

    private async Task LoadThreadAsync(AgentThreadMetadata? thread, CancellationToken ct, bool sendingDraft = false, bool markRead = false)
    {
        if (_draftLoaded && thread?.Id == _selectedThread?.Id)
        {
            ApplyThread(thread, preserveDraft: true);
            if (thread is not null && (IsInSight || markRead))
                await _sessions.MarkReadAsync(_host.Runtime, thread.Id, ct);
            return;
        }

        if (!sendingDraft)
            await SaveDraftAsync();
        string? claimedNewThreadDraftKey = null;
        string targetDraftKey;
        if (thread is not null)
        {
            targetDraftKey = AgentDraftStore.Key(thread.Id);
        }
        else if (_newThreadDraftKey is not null)
        {
            targetDraftKey = _newThreadDraftKey;
        }
        else
        {
            claimedNewThreadDraftKey = _sessions.ClaimNewThreadDraftKey(this, _restoredNewThreadDraftKey);
            targetDraftKey = claimedNewThreadDraftKey;
        }

        using IDisposable? kept = thread is null ? null : _sessions.KeepController(thread.Id);
        AgentThreadController? controller;
        AgentDraftEntry draft;
        try
        {
            controller = thread is null ? null : _sessions.GetOrCreate(_host, thread.Id);
            if (controller is not null)
                await controller.LoadAsync(thread!, ct);
            draft = await _sessions.LoadDraftByKeyAsync(targetDraftKey, ct);
            ct.ThrowIfCancellationRequested();
            if (controller is not null && _sessions.Find(controller.ThreadId) != controller)
                return;
        }
        catch
        {
            if (claimedNewThreadDraftKey is not null)
                _sessions.ReleaseNewThreadDraftKey(claimedNewThreadDraftKey, this);
            throw;
        }

        if (sendingDraft && _newThreadDraftKey is not null)
            await _sessions.SaveDraftByKeyAsync(_newThreadDraftKey, null, this);

        if (claimedNewThreadDraftKey is not null)
        {
            _newThreadDraftKey = claimedNewThreadDraftKey;
            _restoredNewThreadDraftKey = null;
        }

        AttachController(controller);
        ApplyThread(thread is null ? null : _threads.FirstOrDefault(item => item.Id == thread.Id) ?? thread);
        if (Transcript.LimitedTurnId is not null)
            _ = RequestUsageLimitsAsync();
        await RestoreDraftAsync(draft.Draft, ct);
        if (thread is not null && (IsInSight || markRead))
            await _sessions.MarkReadAsync(_host.Runtime, thread.Id, ct);
    }

    private void ApplyThread(AgentThreadMetadata? thread, bool preserveDraft = false)
    {
        bool selectionChanged = _selectedThread?.Id != thread?.Id;
        bool providerChanged = _selectedThread?.ProviderId != thread?.ProviderId;
        _selectedThread = thread;
        if (thread is not null)
        {
            if (providerChanged)
                _pickerProviderId = thread.ProviderId;
            UpdateProviderSelection();
            SetPermissionMode(PermissionModes.First(item => item.Mode == thread.PermissionMode));
        }
        else if (!preserveDraft)
        {
            _draftProviderId = null;
            _draftModel = null;
            _useDefaultPermission = true;
            UpdateProviderSelection();
            SetPermissionMode(PermissionModes.First(item => item.Mode == _host.DefaultPermissionMode));
        }

        if (selectionChanged)
        {
            ResetPromptHistory();
            ResetComposerSuggestions();
            UpdateThreadRows();
        }
        Notify(
            nameof(SelectedThread),
            nameof(SelectedThreadId),
            nameof(IsRegeneratingTitle),
            nameof(ThreadTitle),
            nameof(ThreadPickerTooltip),
            nameof(ThreadPinLabel),
            nameof(ThreadArchiveLabel));
        NotifyAvailability();
    }

    internal Task RenameThreadAsync(AgentThreadMetadata thread, string name, bool isAutomatic = false) => ManageAsync(async ct =>
    {
        if (string.IsNullOrWhiteSpace(name))
            return;
        var renamed = await _host.Runtime.RenameThreadAsync(_projectPath, thread.Id, name.Trim(), ct, isAutomatic);
        ReplaceThread(renamed);
    });

    internal Task DeleteThreadAsync(AgentThreadMetadata thread) => ManageAsync(async ct =>
    {
        var controller = _sessions.GetOrCreate(_host, thread.Id);
        if (!controller.TryBeginConfiguration())
            return;
        try
        {
            AgentDraft? draft = null;
            try
            {
                draft = (await _sessions.LoadDraftAsync(thread.Id, ct)).Draft;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                s_logger.LogWarning(ex, "Could not read the draft of an agent thread being deleted; its files stay.");
            }
            await _host.Runtime.DeleteThreadAsync(_projectPath, thread.Id, ct);
            await _sessions.RemoveAsync(thread.Id);
            // The thread's unsent draft goes with it, and so do the files the composer saved for that draft.
            foreach (string path in (draft?.Attachments ?? []).Select(file => file.Path)
                .Concat((draft?.Notes ?? []).Select(note => note.ImagePath).OfType<string>()))
                DeleteUnsentAttachment(path);
            if (_selectedThread?.Id == thread.Id)
                await LoadThreadAsync(RecentThreads.FirstOrDefault()?.Thread, ct);
        }
        finally
        {
            controller.EndConfiguration();
        }
    });

    internal Task SetPermissionModeAsync(AgentPermissionChoiceItem choice)
    {
        if (!CanConfigure)
            return Task.CompletedTask;
        if (_selectedThread is null)
        {
            _useDefaultPermission = false;
            SetPermissionMode(choice);
            return Task.CompletedTask;
        }
        return ConfigureThreadAsync((controller, ct) => _host.Runtime.SetPermissionModeAsync(_projectPath, controller.ThreadId, choice.Mode, ct));
    }

    private void SetPermissionMode(AgentPermissionChoiceItem mode)
    {
        _permissionMode = mode;
        Notify(nameof(SelectedPermissionMode), nameof(PermissionModeTooltip));
    }

    private Task ConfigureThreadAsync(Func<AgentThreadController, CancellationToken, Task<AgentThreadMetadata>> configure) => ManageAsync(async ct =>
    {
        if (_controller is not { } controller || !controller.TryBeginConfiguration())
            return;
        try
        {
            ReplaceThread(await configure(controller, ct));
        }
        finally
        {
            controller.EndConfiguration();
        }
    });

    private void ReplaceThread(AgentThreadMetadata thread) => _sessions.PublishMetadata(thread);

    // For what a thread shows and does, and only a project has threads.
    private IEditorContext Editor => _editor ?? throw new InvalidOperationException("No project is open.");

    public object? GetService(Type serviceType) => _editor?.GetService(serviceType);

    public void ReadFromJson(JsonObject json)
    {
        if (json["AgentThreadId"] is JsonValue value && value.TryGetValue(out string? id))
        {
            _restoreNewThread = AgentProjectThreadSessions.IsNewThreadDraftKey(id);
            _restoredNewThreadDraftKey = _restoreNewThread ? id : null;
            _restoredThreadId = Guid.TryParse(id, out Guid parsed) ? parsed : null;
        }
        if (_restoredNewThreadDraftKey is null
            && json["AgentNewThreadDraftKey"] is JsonValue draftKeyValue
            && draftKeyValue.TryGetValue(out string? savedDraftKey)
            && AgentProjectThreadSessions.IsNewThreadDraftKey(savedDraftKey))
        {
            _restoredNewThreadDraftKey = savedDraftKey;
        }
        if (json["AgentExpandedWork"] is JsonArray sections)
        {
            foreach (var node in sections.OfType<JsonObject>())
            {
                if (node["ThreadId"] is JsonValue thread && thread.TryGetValue(out Guid threadId)
                    && node["TurnId"] is JsonValue turn && turn.TryGetValue(out Guid turnId)
                    && node["Segment"] is JsonValue segment && segment.TryGetValue(out int index) && index >= 0)
                    _expandedWork.Add((threadId, turnId, index));
            }
        }
    }

    public void WriteToJson(JsonObject json)
    {
        var id = _draftLoaded ? _selectedThread?.Id : _restoredThreadId;
        string? draftKey = _newThreadDraftKey ?? _restoredNewThreadDraftKey;
        if (id.HasValue)
            json["AgentThreadId"] = id.Value.ToString("D");
        else if (_draftLoaded || _restoreNewThread)
            json["AgentThreadId"] = draftKey ?? AgentDraftStore.DefaultDraftKey;
        if (id.HasValue && draftKey is not null && draftKey != AgentDraftStore.DefaultDraftKey)
            json["AgentNewThreadDraftKey"] = draftKey;
        if (_expandedWork.Count > 0)
        {
            var sections = new JsonArray();
            foreach (var (threadId, turnId, segment) in _expandedWork)
                sections.Add(new JsonObject { ["ThreadId"] = threadId, ["TurnId"] = turnId, ["Segment"] = segment });
            json["AgentExpandedWork"] = sections;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        ClearEscapeStopHint();
        _draftTimer.Stop();
        _draftTimer.Tick -= OnDraftTimerTick;
        _usageTimer.Stop();
        _ = SaveDraftAsync();
        _sessions.ReleaseNewThreadDraftKey(_newThreadDraftKey, this);
        _newThreadDraftKey = null;
        _sessions.StateChanged -= OnThreadStateChanged;
        _sessions.MetadataChanged -= OnThreadMetadataChanged;
        _sessions.ActivityChanged -= OnThreadActivityChanged;
        _sessions.ActivityNotified -= OnActivityNotified;
        _sessions.DraftChanged -= OnDraftChanged;
        _sessions.FlushingDrafts -= FlushDraft;
        if (_editor is not null)
            _sessions.DetachEditor(_editor);
        CancelDraftSync();
        CancelThreadBodySearch();
        _lifetime.Cancel();
        _lifetime.Dispose();
        _subscriptions.Dispose();
        AttachController(null);
        _exports.Dispose();
        ClearAttachments();
        foreach (var note in _notes)
            note.Dispose();
        UpdateReviewSession(closing: this);
        _header.Dispose();
        IsSelected.Dispose();
    }

    private async Task ManageAsync(Func<CancellationToken, Task> operation)
    {
        if (!CanManage)
            return;
        var completion = _managementCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = _lifetime.Token;
        try
        {
            SetError(null);
            NotifyAvailability();
            await operation(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ReportError(ex);
        }
        finally
        {
            _managementCompletion = null;
            completion.SetResult();
            if (!_disposed)
            {
                NotifyAvailability();
                if (_selectedThread is { } selected && _deletedSelection == selected.Id)
                {
                    _deletedSelection = null;
                    _ = ManageAsync(token => LoadThreadAsync(RecentThreads.FirstOrDefault()?.Thread, token));
                }
            }
        }
    }

    private void ReportError(Exception ex)
    {
        s_logger.LogWarning(ex, "An agent tab operation failed.");
        if (!_disposed)
            SetError(ex.Message);
    }

    private void NotifyAvailability()
    {
        if (_escapeStopTurn.HasValue && (!CanStop || _escapeStopTurn != _controller?.ActiveTurnId))
            ClearEscapeStopHint();
        Notify(
            nameof(CanManage),
            nameof(CanManageSelected),
            nameof(CanRegenerateTitle),
            nameof(CanDeleteSelected),
            nameof(CanConfigure),
            nameof(CanActOnMessages),
            nameof(CanChooseModel),
            nameof(CanManageContext),
            nameof(IsRunning),
            nameof(ShowEmptyState),
            nameof(CanStop));
        NotifyPlaceholder();
        NotifySendActions();
        NotifyQueue();
        UpdateRevertButtons();
        UpdateUsage();
    }

    private void Post(Action callback) => Dispatcher.UIThread.Post(() =>
    {
        if (!_disposed)
            callback();
    }, DispatcherPriority.Normal);
}

internal sealed record AgentProviderChoice(AgentProviderDescriptor Descriptor, bool IsAvailable, string? CliVersion, AgentDiagnostic? Diagnostic)
{
    public string Name => Descriptor.DisplayName;
    public string Availability => Diagnostic?.Kind == AgentDiagnosticKind.OutdatedCli
        ? string.Format(AgentStrings.ProviderOutdatedVersion, CliVersion)
        : CliVersion is { } version ? string.Format(AgentStrings.ProviderAvailableVersion, version)
        : IsAvailable ? AgentStrings.ProviderAvailable : AgentStrings.ProviderUnavailable;
}

internal sealed record AgentPermissionChoiceItem(AgentPermissionMode Mode, string Label, string Description, Icon Icon)
{
    public static AgentPermissionChoiceItem[] CreateAll() =>
    [
        new(AgentPermissionMode.Supervised, AgentStrings.Supervised, AgentStrings.SupervisedDescription, Icon.ShieldLock),
        new(AgentPermissionMode.AutoAcceptEdits, AgentStrings.AutoAcceptEdits, AgentStrings.AutoAcceptEditsDescription, Icon.ShieldTask),
        new(AgentPermissionMode.Auto, AgentStrings.Auto, AgentStrings.AutoDescription, Icon.ShieldCheckmark),
        new(AgentPermissionMode.FullAccess, AgentStrings.FullAccess, AgentStrings.FullAccessDescription, Icon.ShieldProhibited)
    ];
}

internal sealed record AgentStarterPrompt(string Label, string Prompt, Icon Icon);
