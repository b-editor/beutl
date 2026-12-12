using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json.Nodes;
using System.Windows.Input;
using Beutl.Editor.Components.VersionControl.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

internal sealed partial class VersionControlTabViewModel : IToolContext
{
    internal const int HistoryPageSize = 50;
    private static readonly Uri s_gitDownloadsUri = new("https://git-scm.com/downloads");

    private readonly IEditorContext _editorContext;
    private readonly ILogger _logger = Log.CreateLogger<VersionControlTabViewModel>();
    private readonly IProjectVersionControlCoordinator? _versionControlCoordinator;
    private readonly Action<Action> _postToUi;
    private readonly VersionControlRelativeTimeFormatter _relativeTimeFormatter;
    private readonly CompositeDisposable _disposables = [];
    private readonly SemaphoreSlim _historyGate = new(1, 1);
    private readonly ReactivePropertySlim<bool> _showingDetail;
    private readonly IRepositoryAdoptionConfirmationSource? _repositoryAdoptionSource;
    private readonly ReactivePropertySlim<VersionControlPrimaryAction> _primaryAction;
    private readonly ReactiveCommandSlim _disabledPrimaryActionCommand;
    private readonly ReactivePropertySlim<bool> _isPrimaryActionEnabled;
    private readonly ReactivePropertySlim<bool> _isConfiguringRemote;
    private ICommand? _observedPrimaryActionCommand;
    private IProjectVersionControlService? _service;
    private IRepositoryLockRecoveryService? _lockRecoveryService;
    private CancellationTokenSource? _serviceBindingCancellation;
    private CancellationTokenSource? _statusRefreshCancellation;
    private CancellationTokenSource? _remoteOperationCancellation;
    private int _remoteOperationUserCancellation;
    private RemoteMutationLease? _remoteMutationOwner;
    private TaskCompletionSource _remoteOperationCompletion =
        CompletedCompletion();
    private TaskCompletionSource _configureRemoteCompletion =
        CompletedCompletion();
    private int _serviceRevision;
    private int _statusRefreshRevision;
    private long _lastStatusSequence;
    private string? _lastStatusHead;
    private bool _metadataRefreshFailed;
    private int _nextHistoryOffset;
    private int _aheadCount;
    private int _behindCount;
    private int _restoreRequestActive;
    private HistoryIdentity? _historyIdentity;
    private bool _hasMoreHistory;
    private bool _hasUncommittedChanges;
    private bool _disposed;

    private static TaskCompletionSource CompletedCompletion()
    {
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        completion.TrySetResult();
        return completion;
    }

    public VersionControlTabViewModel(
        ToolTabExtension extension,
        IEditorContext editorContext)
        : this(
            extension,
            editorContext,
            editorContext.GetService(
                    typeof(IReadOnlyReactiveProperty<IProjectVersionControlService?>))
                as IReadOnlyReactiveProperty<IProjectVersionControlService?>
                ?? throw new InvalidOperationException(
                    "The editor context does not provide the version-control service observable."),
            editorContext.GetService(typeof(IProjectVersionControlCoordinator))
                as IProjectVersionControlCoordinator,
            VersionControlUiThread.Post,
            timeProvider: null)
    {
    }

    internal VersionControlTabViewModel(
        ToolTabExtension extension,
        IEditorContext editorContext,
        IReadOnlyReactiveProperty<IProjectVersionControlService?> serviceSource,
        IProjectVersionControlCoordinator? versionControlCoordinator,
        Action<Action> postToUi,
        TimeProvider? timeProvider = null)
    {
        Extension = extension;
        _editorContext = editorContext;
        IProjectVersionControlService? service = serviceSource.Value;
        _versionControlCoordinator = versionControlCoordinator;
        _repositoryAdoptionSource = versionControlCoordinator as IRepositoryAdoptionConfirmationSource;
        _postToUi = postToUi;
        _relativeTimeFormatter = new VersionControlRelativeTimeFormatter(timeProvider ?? TimeProvider.System);

        IsTracked = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        IsGitAvailable = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        IsUnavailable = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        IsConflicted = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        IsDetachedHead = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        HasBlockingGuidance = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        HasRecoverableLock = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        StaleLockGuidance = new ReactivePropertySlim<string>(string.Empty)
            .DisposeWith(_disposables);
        DirtySummary = new ReactivePropertySlim<string>()
            .DisposeWith(_disposables);
        StatusMessage = new ReactivePropertySlim<string>(string.Empty)
            .DisposeWith(_disposables);
        IsLoading = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        HasMoreHistory = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        IsHistoryEmpty = new ReactivePropertySlim<bool>(true)
            .DisposeWith(_disposables);
        _showingDetail = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        ShowingDetail = _showingDetail
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        SelectedCommit = new ReactivePropertySlim<VersionControlCommitViewModel?>()
            .DisposeWith(_disposables);
        HasSelectedCommit = SelectedCommit
            .Select(static commit => commit is not null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        CommitMessage = new ReactivePropertySlim<string>()
            .DisposeWith(_disposables);
        RemoteUrl = new ReactivePropertySlim<string>()
            .DisposeWith(_disposables);
        HasRemote = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        HostedRepositoryId = new ReactivePropertySlim<string?>().DisposeWith(_disposables);
        IsHostedGitRemote = HostedRepositoryId.Select(static id => id is not null)
            .ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        OpenOnWebCommand = new AsyncReactiveCommand(IsHostedGitRemote.AsObservable())
            .WithSubscribe(() => RunCommandAsync(() => OpenOnWebAsync(), nameof(OpenOnWebCommand)))
            .DisposeWith(_disposables);
        RemoteProgress = new ReactivePropertySlim<VersionControlRemoteProgress>(new(string.Empty))
            .DisposeWith(_disposables);
        IsRemoteOperationRunning = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        _isConfiguringRemote = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        IsNestedRepository = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        RepositoryScopeText = new ReactivePropertySlim<string>(string.Empty)
            .DisposeWith(_disposables);
        PendingRepositoryAdoption = new ReactivePropertySlim<RepositoryAdoptionRequest?>()
            .DisposeWith(_disposables);
        HasPendingRepositoryAdoption = PendingRepositoryAdoption
            .Select(static request => request is not null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        CanEnableVersionControl = IsGitAvailable.CombineLatest(
                IsTracked, HasPendingRepositoryAdoption,
                static (available, tracked, pendingAdoption) => available && !tracked && !pendingAdoption)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        IsEnablingVersionControl = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        EnableActionLabel = IsEnablingVersionControl
            .Select(static enabling => enabling
                ? Strings.VersionControl_Enabling
                : Strings.VersionControl_Enable)
            .ToReadOnlyReactivePropertySlim(Strings.VersionControl_Enable)!
            .DisposeWith(_disposables);

        LoadMoreCommand = new AsyncReactiveCommand()
            .WithSubscribe(() => RunCommandAsync(LoadMoreAsync, nameof(LoadMoreCommand)))
            .DisposeWith(_disposables);
        BackToHistoryCommand = new ReactiveCommandSlim(ShowingDetail)
            .WithSubscribe(ShowHistory)
            .DisposeWith(_disposables);
        AcceptRepositoryAdoptionCommand = new ReactiveCommandSlim(HasPendingRepositoryAdoption)
            .WithSubscribe(() => PendingRepositoryAdoption.Value?.Respond(true))
            .DisposeWith(_disposables);
        CancelRepositoryAdoptionCommand = new ReactiveCommandSlim(HasPendingRepositoryAdoption)
            .WithSubscribe(() => PendingRepositoryAdoption.Value?.Respond(false))
            .DisposeWith(_disposables);
        EnableVersionControlCommand = new AsyncReactiveCommand(CanEnableVersionControl)
            .WithSubscribe(() => RunCommandAsync(
                EnableVersionControlAsync,
                nameof(EnableVersionControlCommand)))
            .DisposeWith(_disposables);
        // AsyncReactiveCommand rewrites a writable property it is given as its busy flag, so this
        // command gets AsObservable().
        DownloadGitCommand = new AsyncReactiveCommand(IsUnavailable.AsObservable())
            .WithSubscribe(DownloadGitAsync)
            .DisposeWith(_disposables);
        IObservable<bool> canMutate = ObserveCanMutate();
        CommitCommand = new AsyncReactiveCommand(
                canMutate.CombineLatest(
                    CommitMessage.Select(static message => !string.IsNullOrWhiteSpace(message)),
                    static (canRun, hasMessage) => canRun && hasMessage))
            .WithSubscribe(CommitManualAsync)
            .DisposeWith(_disposables);
        IObservable<bool> canUpdateRemote = ObserveCanUpdateRemote();
        IObservable<bool> canConfigureRemote = ObserveCanConfigureRemote();
        SetRemoteCommand = new AsyncReactiveCommand(canConfigureRemote)
            .WithSubscribe(SetRemoteAsync)
            .DisposeWith(_disposables);
        PublishBranchCommand = new AsyncReactiveCommand(
                canUpdateRemote.CombineLatest(
                    HasRemote,
                    static (canRun, hasRemote) => canRun && !hasRemote))
            .WithSubscribe(PublishBranchAsync)
            .DisposeWith(_disposables);
        IObservable<bool> canRunRemoteOperation = canMutate.CombineLatest(
            HasRemote,
            IsRemoteOperationRunning,
            static (canRun, hasRemote, isRunning) => canRun && hasRemote && !isRunning);
        PushCommand = new AsyncReactiveCommand(
                canUpdateRemote.CombineLatest(
                    HasRemote,
                    static (canRun, hasRemote) => canRun && hasRemote))
            .WithSubscribe(PushAsync)
            .DisposeWith(_disposables);
        PruneLocalLfsCommand = new AsyncReactiveCommand(canRunRemoteOperation.CombineLatest(
                IsNestedRepository, static (canRun, nested) => canRun && !nested))
            .WithSubscribe(PruneLocalLfsAsync)
            .DisposeWith(_disposables);
        PullCommand = new AsyncReactiveCommand(canRunRemoteOperation)
            .WithSubscribe(PullAsync)
            .DisposeWith(_disposables);
        // Combining works without a remote too, and like the remote operations it waits for one to end.
        CanCombineHistory = canMutate.CombineLatest(
                IsRemoteOperationRunning,
                static (canRun, isRunning) => canRun && !isRunning)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        ShowLoadMore = HasMoreHistory.CombineLatest(
                IsCombining,
                static (hasMore, combining) => hasMore && !combining)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        ConfirmCombineCommand = new AsyncReactiveCommand(CanConfirmCombine.AsObservable())
            .WithSubscribe(() => RunCommandAsync(ConfirmCombineAsync, nameof(ConfirmCombineCommand)))
            .DisposeWith(_disposables);
        // A running combine cannot be left: its bar shows the progress until it finishes.
        CancelCombineCommand = new ReactiveCommandSlim(
                IsCombining.CombineLatest(IsCombineRunning, static (combining, running) => combining && !running))
            .WithSubscribe(CancelCombine)
            .DisposeWith(_disposables);
        // Another version-control operation starting leaves the mode; the combine's own does not.
        IsRemoteOperationRunning
            .Where(running => running && !IsCombineRunning.Value)
            .Subscribe(_ => LeaveCombineMode())
            .DisposeWith(_disposables);
        IsCombining.DisposeWith(_disposables);
        CombineBoundary.DisposeWith(_disposables);
        IsCombinePreviewLoading.DisposeWith(_disposables);
        IsCombineRunning.DisposeWith(_disposables);
        CombineHeaderText.DisposeWith(_disposables);
        CombineSummaryText.DisposeWith(_disposables);
        CombineTagsText.DisposeWith(_disposables);
        CanConfirmCombine.DisposeWith(_disposables);
        CancelRemoteOperationCommand = new ReactiveCommandSlim(
                IsRemoteOperationRunning)
            .WithSubscribe(CancelRemoteOperation)
            .DisposeWith(_disposables);
        _disabledPrimaryActionCommand = new ReactiveCommandSlim(Observable.Return(false))
            .DisposeWith(_disposables);
        _primaryAction = new ReactivePropertySlim<VersionControlPrimaryAction>(
                new(
                    Strings.VersionControl_UpToDate,
                    _disabledPrimaryActionCommand))
            .DisposeWith(_disposables);
        PrimaryAction = _primaryAction
            .ToReadOnlyReactivePropertySlim(_primaryAction.Value)!
            .DisposeWith(_disposables);
        _isPrimaryActionEnabled = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        IsPrimaryActionEnabled = _isPrimaryActionEnabled
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        InvokePrimaryActionCommand = new ReactiveCommandSlim()
            .WithSubscribe(InvokePrimaryAction)
            .DisposeWith(_disposables);
        SetDefaultInteractionHandlers();
        ObservePrimaryActionInputs();
        ObserveRepositoryAdoption();
        InitializeCommitChanges();
        InitializeWorkingChanges();
        BindServiceSource(serviceSource, service);
    }

    private IObservable<bool> ObserveCanMutate()
    {
        return IsTracked.CombineLatest(
            HasBlockingGuidance,
            IsRemoteOperationRunning,
            _isConfiguringRemote,
            static (tracked, blocked, isRunning, isConfiguring) =>
                tracked && !blocked && !isRunning && !isConfiguring);
    }

    // Pushing and publishing leave the worktree and the index alone, so, as with plain Git, an
    // unresolved conflict does not block them the way it blocks commits and pulls. A detached HEAD
    // still does, because both need a checked-out branch.
    private IObservable<bool> ObserveCanUpdateRemote()
    {
        return IsTracked.CombineLatest(
            HasBlockingGuidance,
            IsConflicted,
            IsDetachedHead,
            IsUnavailable,
            IsRemoteOperationRunning,
            _isConfiguringRemote,
            static (tracked, blocked, conflicted, detached, unavailable, isRunning, isConfiguring) =>
                tracked
                && (!blocked || (conflicted && !detached && !unavailable))
                && !isRunning
                && !isConfiguring);
    }

    // Configuring the remote needs no branch, so neither a conflict nor a detached HEAD blocks it.
    private IObservable<bool> ObserveCanConfigureRemote()
    {
        return IsTracked.CombineLatest(
            IsUnavailable,
            IsRemoteOperationRunning,
            _isConfiguringRemote,
            static (tracked, unavailable, isRunning, isConfiguring) =>
                tracked && !unavailable && !isRunning && !isConfiguring);
    }

    [MemberNotNull(
        nameof(RequestBranchNameAsync),
        nameof(ShowRemoteResultAsync),
        nameof(RequestEnableVersionControlAsync),
        nameof(LaunchUriAsync))]
    private void SetDefaultInteractionHandlers()
    {
        RequestBranchNameAsync = static _ => Task.FromResult<string?>(null);
        ShowRemoteResultAsync = ShowRemoteResultNotificationAsync;
        RequestEnableVersionControlAsync = static () => Task.CompletedTask;
        LaunchUriAsync = static _ => Task.FromResult(false);
    }

    private void ObservePrimaryActionInputs()
    {
        IsRemoteOperationRunning
            .Subscribe(_ => UpdatePrimaryAction())
            .DisposeWith(_disposables);
        HasRemote
            .Subscribe(_ => UpdatePrimaryAction())
            .DisposeWith(_disposables);
    }

    private void ObserveRepositoryAdoption()
    {
        if (_repositoryAdoptionSource is not null)
        {
            _repositoryAdoptionSource.RepositoryAdoptionChanged += OnRepositoryAdoptionChanged;
            PendingRepositoryAdoption.Value = _repositoryAdoptionSource.PendingRepositoryAdoption;
        }
    }

    [MemberNotNull(nameof(Initialization))]
    private void BindServiceSource(
        IReadOnlyReactiveProperty<IProjectVersionControlService?> serviceSource,
        IProjectVersionControlService? service)
    {
        Initialization = RebindServiceAsync(service);
        serviceSource
            .Subscribe(publishedService =>
            {
                if (!ReferenceEquals(publishedService, _service))
                {
                    OnServicePublished(publishedService);
                }
            })
            .DisposeWith(_disposables);
    }

    private static string GetRepositoryScopeText(IProjectVersionControlService? service)
    {
        return service?.Repository is { IsNestedInForeignRepo: true } repository
            ? string.Format(
                CultureInfo.CurrentCulture,
                Strings.VersionControl_EnclosingRepositoryScopeFormat,
                repository.RepoRoot)
            : string.Empty;
    }

    public ToolTabExtension Extension { get; }

    public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();

    public IReadOnlyReactiveProperty<string> Header { get; }
        = new ReactivePropertySlim<string>(Strings.VersionControl);

    public ReactivePropertySlim<bool> IsTracked { get; }

    public ReactivePropertySlim<bool> IsGitAvailable { get; }

    public ReactivePropertySlim<bool> IsUnavailable { get; }

    public ReactivePropertySlim<bool> IsConflicted { get; }

    public ReactivePropertySlim<bool> IsDetachedHead { get; }

    public ReactivePropertySlim<bool> HasBlockingGuidance { get; }

    public ReactivePropertySlim<bool> HasRecoverableLock { get; }

    public ReactivePropertySlim<string> StaleLockGuidance { get; }

    public ReactivePropertySlim<string> DirtySummary { get; }

    public ReactivePropertySlim<RepositoryAdoptionRequest?> PendingRepositoryAdoption { get; }

    public ReadOnlyReactivePropertySlim<bool> HasPendingRepositoryAdoption { get; }

    public ReactiveCommandSlim AcceptRepositoryAdoptionCommand { get; }

    public ReactiveCommandSlim CancelRepositoryAdoptionCommand { get; }

    public ReactivePropertySlim<string> StatusMessage { get; }

    public ReactivePropertySlim<bool> IsLoading { get; }

    public ReactivePropertySlim<bool> HasMoreHistory { get; }

    public ReactivePropertySlim<bool> IsHistoryEmpty { get; }

    public ReadOnlyReactivePropertySlim<bool> ShowingDetail { get; }

    public ObservableCollection<VersionControlCommitViewModel> Commits { get; } = [];

    public ReactivePropertySlim<VersionControlCommitViewModel?> SelectedCommit { get; }

    public ReadOnlyReactivePropertySlim<bool> HasSelectedCommit { get; }

    public ReactivePropertySlim<string> CommitMessage { get; }

    public ReactivePropertySlim<string> RemoteUrl { get; }

    public ReactivePropertySlim<bool> HasRemote { get; }

    public ReactivePropertySlim<string?> HostedRepositoryId { get; }

    public ReadOnlyReactivePropertySlim<bool> IsHostedGitRemote { get; }

    public ReadOnlyReactivePropertySlim<bool> CanCombineHistory { get; }

    // Load more is hidden while the combine bar takes its place.
    public ReadOnlyReactivePropertySlim<bool> ShowLoadMore { get; }

    public AsyncReactiveCommand PruneLocalLfsCommand { get; }

    public AsyncReactiveCommand ConfirmCombineCommand { get; }

    public ReactiveCommandSlim CancelCombineCommand { get; }

    public AsyncReactiveCommand OpenOnWebCommand { get; }

    public ReactivePropertySlim<VersionControlRemoteProgress> RemoteProgress { get; }

    public ReactivePropertySlim<bool> IsRemoteOperationRunning { get; }

    public ReactivePropertySlim<bool> IsNestedRepository { get; }

    public ReactivePropertySlim<string> RepositoryScopeText { get; }

    public ReadOnlyReactivePropertySlim<bool> CanEnableVersionControl { get; }

    public ReactivePropertySlim<bool> IsEnablingVersionControl { get; }

    public ReadOnlyReactivePropertySlim<string> EnableActionLabel { get; }

    public AsyncReactiveCommand LoadMoreCommand { get; }

    public ReactiveCommandSlim BackToHistoryCommand { get; }

    public AsyncReactiveCommand EnableVersionControlCommand { get; }

    public AsyncReactiveCommand DownloadGitCommand { get; }

    public AsyncReactiveCommand CommitCommand { get; }

    public AsyncReactiveCommand SetRemoteCommand { get; }

    public AsyncReactiveCommand PublishBranchCommand { get; }

    public AsyncReactiveCommand PushCommand { get; }

    public AsyncReactiveCommand PullCommand { get; }

    public ReactiveCommandSlim CancelRemoteOperationCommand { get; }

    internal ReadOnlyReactivePropertySlim<VersionControlPrimaryAction> PrimaryAction { get; }

    internal ReadOnlyReactivePropertySlim<bool> IsPrimaryActionEnabled { get; }

    internal ReactiveCommandSlim InvokePrimaryActionCommand { get; }

    // Test seam: the latest asynchronous refresh, which tests await.
    public Task Initialization { get; private set; }

    public Func<CommitInfo, Task<string?>> RequestBranchNameAsync { get; set; }

    public Func<RemoteOpResult, Task> ShowRemoteResultAsync { get; set; }

    public Func<Task> RequestEnableVersionControlAsync { get; set; }

    public Func<Uri, Task<bool>> LaunchUriAsync { get; set; }

    public object? GetService(Type serviceType)
    {
        return _editorContext.GetService(serviceType);
    }

    public void ReadFromJson(JsonObject json)
    {
    }

    public void WriteToJson(JsonObject json)
    {
    }

    internal event EventHandler? Disposed;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Disposed?.Invoke(this, EventArgs.Empty);
        Interlocked.Increment(ref _statusRefreshRevision);
        if (_repositoryAdoptionSource is not null)
        {
            _repositoryAdoptionSource.RepositoryAdoptionChanged -= OnRepositoryAdoptionChanged;
        }

        DetachServiceEvents();
        _statusRefreshCancellation?.Cancel();
        _serviceBindingCancellation?.Cancel();
        _serviceBindingCancellation?.Dispose();

        // Stops a preview still fetching, which would otherwise hold the coordinator's operation gate.
        LeaveCombineMode();
        CancelWorkingChanges();
        CancelCommitChanges();
        TryCancel(Volatile.Read(ref _remoteOperationCancellation));
        if (_observedPrimaryActionCommand is not null)
        {
            _observedPrimaryActionCommand.CanExecuteChanged -=
                OnPrimaryActionCanExecuteChanged;
            _observedPrimaryActionCommand = null;
        }

        DisposeAndClearHistoryItems();
        IsSelected.Dispose();
        _disposables.Dispose();
    }
}
