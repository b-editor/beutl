using System.Collections.ObjectModel;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Editor.Components.AiWorkspaceTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services.AI;
using Beutl.Editor.Services.Captions;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.AiWorkspaceTab.ViewModels;

public sealed partial class AiJobCenterViewModel : IDisposable, IAsyncDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly LifetimeCancellationSource _lifetimeCts = new();
    private readonly AsyncOperationLifetime _operations = new();
    private readonly object _lifetimeGate = new();
    private readonly ILogger _logger = Log.CreateLogger<AiJobCenterViewModel>();
    private readonly IAiJobResultEditorContext _editor;
    private readonly IAiEntitlementService _entitlements;
    private readonly IAuthenticatedContentService _content;
    private readonly IAiJobClient _jobClient;
    private readonly IAiJobMonitor _jobMonitor;
    private readonly IAiJobKindRegistry _jobKinds;
    private readonly AiJobResultRegistry _resultHandlers;
    private readonly AiJobResultContext _resultContext;
    private readonly AiRequestRecoveryContext _requestRecoveryContext;
    // Names each retry by its source job, so a retry whose answer was lost is asked for again, not bought again.
    private readonly AiRequestKey _retryKey;
    private readonly ObservableCollection<AiJobItemViewModel> _jobs = [];
    private string? _operationError;
    private string? _snapshotError;
    private AiJobItemViewModel? _confirmationItem;
    private bool _isDisposed;
    private Task? _disposeTask;
    private readonly SemaphoreSlim _previewLoadGate = new(4, 4);
    private readonly HashSet<AiJobItemViewModel> _visiblePreviewItems = [];
    private long _snapshotSequence;
    private long _appliedSnapshotSequence;

    internal AiJobCenterViewModel(
        IAiJobResultEditorContext editor,
        IAiEntitlementService entitlements,
        IAuthenticatedContentService content,
        IAiJobClient jobClient,
        IAiJobMonitor jobMonitor,
        IAiJobKindRegistry jobKinds,
        AiJobResultRegistry resultHandlers,
        AiRequestRecoveryContext requestRecoveryContext,
        Func<AiCaptionHistoryResult, Task<bool>>? openCaptionResult)
    {
        _editor = editor ?? throw new ArgumentNullException(nameof(editor));
        _entitlements = entitlements ?? throw new ArgumentNullException(nameof(entitlements));
        _content = content ?? throw new ArgumentNullException(nameof(content));
        _jobClient = jobClient ?? throw new ArgumentNullException(nameof(jobClient));
        _jobMonitor = jobMonitor ?? throw new ArgumentNullException(nameof(jobMonitor));
        _jobKinds = jobKinds ?? throw new ArgumentNullException(nameof(jobKinds));
        _resultHandlers = resultHandlers ?? throw new ArgumentNullException(nameof(resultHandlers));
        _resultContext = new AiJobResultContext(_editor, _content, openCaptionResult);
        _requestRecoveryContext = requestRecoveryContext;
        _retryKey = new AiRequestKey(recoveryContext: requestRecoveryContext, operation: RetryOperation);
        Jobs = new ReadOnlyObservableCollection<AiJobItemViewModel>(_jobs);
        Usage = new AiUsageViewModel(_entitlements.Entitlements).DisposeWith(_disposables);

        Refresh = new AsyncReactiveCommand(
                IsLoading.CombineLatest(
                    IsAuthenticationRequired,
                    (isLoading, authenticationRequired) => !isLoading && !authenticationRequired))
            .WithSubscribe(() => RefreshJobsAsync(append: false))
            .DisposeWith(_disposables);
        LoadMore = new AsyncReactiveCommand(
                HasMore.CombineLatest(
                    IsLoading,
                    IsAuthenticationRequired,
                    (hasMore, isLoading, authenticationRequired) =>
                        hasMore && !isLoading && !authenticationRequired))
            .WithSubscribe(() => RefreshJobsAsync(append: true))
            .DisposeWith(_disposables);

        _jobMonitor.Snapshot
            .Subscribe(QueueSnapshot)
            .DisposeWith(_disposables);
        _jobMonitor.AcquirePolling().DisposeWith(_disposables);
        _ = RefreshEntitlementsAsync();
    }

    public ReadOnlyObservableCollection<AiJobItemViewModel> Jobs { get; }

    internal AiUsageViewModel Usage { get; }

    public ReactivePropertySlim<bool> IsLoading { get; } = new();

    public ReactivePropertySlim<bool> IsInitialLoading { get; } = new();

    public ReactivePropertySlim<bool> IsListLoading { get; } = new();

    public ReactivePropertySlim<bool> IsAuthenticationRequired { get; } = new();

    public ReactivePropertySlim<bool> HasJobs { get; } = new();

    public ReactivePropertySlim<bool> HasMore { get; } = new();

    public ReactivePropertySlim<bool> ShowEmptyState { get; } = new();

    public ReactivePropertySlim<bool> ShowListFooter { get; } = new();

    public ReactivePropertySlim<string?> Error { get; } = new();

    public ReactivePropertySlim<bool> IsConfirmationOpen { get; } = new();

    public ReactivePropertySlim<bool> IsConfirmationLoading { get; } = new();

    public ReactivePropertySlim<bool> CanConfirm { get; } = new();

    public ReactivePropertySlim<string> ConfirmationTitle { get; } = new(string.Empty);

    public ReactivePropertySlim<string> ConfirmationMessage { get; } = new(string.Empty);

    public ReactivePropertySlim<string> ConfirmationActionText { get; } = new(string.Empty);

    public AsyncReactiveCommand Refresh { get; }

    public AsyncReactiveCommand LoadMore { get; }

    public async Task DeleteJobAsync(AiJobItemViewModel item)
    {
        using AsyncOperationLifetime.Operation? lifetimeOperation = _operations.TryEnter();
        if (lifetimeOperation is null)
            return;
        ArgumentNullException.ThrowIfNull(item);
        if (!item.IsTerminal)
            return;

        using IDisposable? operation = TryBeginOperation(item);
        if (operation is null)
            return;

        AiAccountJobScope? account = null;
        try
        {
            using var job = account = new AiAccountJobScope(_requestRecoveryContext);
            using CancellationTokenSource cancellation = job.Link(lifetimeOperation.CancellationToken);
            CancellationToken token = cancellation.Token;
            try
            {
                using IDisposable scope = job.Enter(token);
                await _jobClient.DeleteAsync(new AiJobId(item.Id), token);
            }
            catch (AiJobNotFoundException)
            {
                // A different tab may have already removed the job. Re-read the list.
            }
            if (!IsDisposed)
            {
                using IDisposable scope = job.Enter(token);
                await _jobMonitor.RefreshAsync(token);
            }
        }
        catch (Exception) when (account?.AccountChanged == true)
        {
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete AI job {JobId}", item.Id);
            SetOperationError(Strings.AiJobCenter_DeleteFailed);
        }
    }

    private const string RetryOperation = "job.retry";

    private async Task RetryJobAsync(AiJobItemViewModel item)
    {
        using AsyncOperationLifetime.Operation? lifetimeOperation = _operations.TryEnter();
        if (lifetimeOperation is null)
            return;
        ArgumentNullException.ThrowIfNull(item);
        if (!item.CanRetry)
            return;

        using IDisposable? operation = TryBeginOperation(item);
        if (operation is null)
            return;

        AiAccountJobScope? account = null;
        try
        {
            using var job = account = new AiAccountJobScope(_requestRecoveryContext);
            using CancellationTokenSource cancellation = job.Link(lifetimeOperation.CancellationToken);
            CancellationToken token = cancellation.Token;
            await SubmitRetryAsync(item, job, token);
            item.MarkRetrySubmitted();

            if (!IsDisposed)
            {
                using IDisposable scope = job.Enter(token);
                await RefreshAfterRetryAsync(item, token);
            }
        }
        catch (Exception) when (account?.AccountChanged == true)
        {
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (AiRequestFailure.Classify(ex) is { } failure)
        {
            SetOperationError(failure.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retry AI job {JobId}", item.Id);
            SetOperationError(Strings.AiJobCenter_RetryFailed);
        }
    }

    // The server checks the model, the request and the balance again before it charges for the new job.
    private async Task SubmitRetryAsync(AiJobItemViewModel item, AiAccountJobScope account, CancellationToken cancellationToken)
    {
        AiJobId source = item.Job.Id;
        AiRequestName name;
        using (account.Enter(cancellationToken))
            name = _retryKey.NameFor(source.Value);
        try
        {
            await AiMeteredDispatch.SendAsync(
                account,
                name,
                _ => Task.FromResult(true),
                token => _jobClient.RetryAsync(source, name.Key, token),
                withdrawn => _retryKey.WithdrawAfterNoReservation(withdrawn),
                cancellationToken);
        }
        catch (Exception ex) when (!account.AccountChanged && AiRequestFailure.Classify(ex) is { RetiresName: true })
        {
            _retryKey.Retire(name);
            throw;
        }

        account.ThrowIfInvalid(cancellationToken);
        _retryKey.Retire(name);
    }

    // The retry has gone out; a list that fails to refresh is reported but does not undo it.
    private async Task RefreshAfterRetryAsync(AiJobItemViewModel item, CancellationToken cancellationToken)
    {
        try
        {
            await _jobMonitor.RefreshAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "AI job {JobId} was retried, but refreshing the job list failed",
                item.Id);
            SetOperationError(Strings.AiJobCenter_LoadFailed);
        }
    }

    public async Task AddToSceneAsync(AiJobItemViewModel item)
    {
        using AsyncOperationLifetime.Operation? lifetimeOperation = _operations.TryEnter();
        if (lifetimeOperation is null)
            return;
        ArgumentNullException.ThrowIfNull(item);
        if (!item.CanAddToScene)
            return;

        using IDisposable? operation = TryBeginOperation(item);
        if (operation is null)
            return;

        try
        {
            AiJobStatusSemantics status = _jobKinds.GetStatus(item.Job);
            if (!_resultHandlers.TryGetApplicator(item.Job.Kind, out IAiJobResultApplicator? applicator)
                || !applicator.CanApply(item.Job, status))
            {
                return;
            }

            await applicator.ApplyAsync(
                item.Job,
                _resultContext,
                lifetimeOperation.CancellationToken);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add AI job {JobId} result to the scene", item.Id);
            SetOperationError(Strings.AiJobCenter_AddFailed);
        }
    }

    public void Dispose()
    {
        _ = DisposeAsync().AsTask().ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifetimeGate)
        {
            if (_disposeTask is not null)
                return new ValueTask(_disposeTask);

            _isDisposed = true;
            var completion = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeTask = completion.Task;
            _ = CompleteDisposeAsync(completion);
            return new ValueTask(completion.Task);
        }
    }

    private async Task CompleteDisposeAsync(TaskCompletionSource completion)
    {
        CancelConfirmation();
        try
        {
            await _operations.DisposeAsync(
            cancelAdditionalWork: () =>
            {
                try { _lifetimeCts.Cancel(); }
                catch (Exception ex) { _logger.LogDebug(ex, "AI job center lifetime cancellation callback failed"); }
            },
            disposeResources: () =>
            {
                _disposables.Dispose();
                _retryKey.Dispose();
                foreach (AiJobItemViewModel job in _jobs) job.Dispose();
                _jobs.Clear();
                _visiblePreviewItems.Clear();
                IsLoading.Dispose();
                IsInitialLoading.Dispose();
                IsListLoading.Dispose();
                IsAuthenticationRequired.Dispose();
                HasJobs.Dispose();
                HasMore.Dispose();
                ShowEmptyState.Dispose();
                ShowListFooter.Dispose();
                Error.Dispose();
                IsConfirmationOpen.Dispose();
                IsConfirmationLoading.Dispose();
                CanConfirm.Dispose();
                ConfirmationTitle.Dispose();
                ConfirmationMessage.Dispose();
                ConfirmationActionText.Dispose();
                _previewLoadGate.Dispose();
                _lifetimeCts.Dispose();
                return ValueTask.CompletedTask;
            });
            completion.TrySetResult();
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private bool IsDisposed => Volatile.Read(ref _isDisposed);

    private async Task RefreshJobsAsync(bool append)
    {
        using AsyncOperationLifetime.Operation? lifetimeOperation = _operations.TryEnter();
        if (lifetimeOperation is null)
            return;
        SetOperationError(null);
        if (append)
        {
            await _jobMonitor.LoadNextPageAsync(lifetimeOperation.CancellationToken);
        }
        else
        {
            await _jobMonitor.RefreshAsync(lifetimeOperation.CancellationToken);
        }
    }

    private async Task RefreshEntitlementsAsync()
    {
        using AsyncOperationLifetime.Operation? lifetimeOperation = _operations.TryEnter();
        if (lifetimeOperation is null)
            return;
        try
        {
            await _entitlements.RefreshAsync(lifetimeOperation.CancellationToken);
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "AI entitlement refresh failed while opening the job center");
        }
    }

    private void QueueSnapshot(AiJobMonitorSnapshot snapshot)
    {
        if (IsDisposed)
            return;

        long sequence = Interlocked.Increment(ref _snapshotSequence);

        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplySnapshot(snapshot, sequence);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ApplySnapshot(snapshot, sequence));
        }
    }

    internal void ApplySnapshot(AiJobMonitorSnapshot snapshot)
        => ApplySnapshot(snapshot, Interlocked.Increment(ref _snapshotSequence));

    internal void ApplySnapshot(AiJobMonitorSnapshot snapshot, long sequence)
    {
        lock (_lifetimeGate)
        {
            if (_isDisposed || sequence < _appliedSnapshotSequence)
                return;
            _appliedSnapshotSequence = sequence;

            var existing = _jobs.ToDictionary(item => item.Id, StringComparer.Ordinal);
            var desired = new List<AiJobItemViewModel>(snapshot.Jobs.Length);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (AiJob response in snapshot.Jobs)
            {
                string id = response.Id.Value;
                if (!seen.Add(id))
                    continue;

                if (existing.TryGetValue(id, out AiJobItemViewModel? item))
                {
                    item.Update(response);
                }
                else
                {
                    item = new AiJobItemViewModel(response, _jobKinds, _resultHandlers);
                }

                desired.Add(item);
            }

            SynchronizeJobs(desired);
            _visiblePreviewItems.RemoveWhere(item => !_jobs.Contains(item));
            if (_confirmationItem is not null && !_jobs.Contains(_confirmationItem))
            {
                CancelConfirmation();
            }

            bool hasJobs = _jobs.Count > 0;
            bool authenticationRequired = snapshot.Error is AuthenticationRequiredException;
            if (authenticationRequired != IsAuthenticationRequired.Value)
            {
                _operationError = null;
            }

            IsAuthenticationRequired.Value = authenticationRequired;
            IsLoading.Value = snapshot.IsLoading;
            IsInitialLoading.Value = snapshot.IsLoading && !hasJobs;
            IsListLoading.Value = snapshot.IsLoading && hasJobs;
            HasJobs.Value = hasJobs;
            HasMore.Value = snapshot.NextCursor is not null;
            ShowEmptyState.Value = !snapshot.IsLoading && !hasJobs && snapshot.Error is null;
            ShowListFooter.Value = hasJobs && (snapshot.IsLoading || snapshot.NextCursor is not null);
            _snapshotError = snapshot.Error switch
            {
                null => null,
                AuthenticationRequiredException => Strings.AiAuthenticationRequired,
                _ => Strings.AiJobCenter_LoadFailed,
            };
            UpdateVisibleError();
            LoadVisiblePreviews_NoLock();
        }
    }

    private void SynchronizeJobs(IReadOnlyList<AiJobItemViewModel> desired)
    {
        // First, so that the jobs below one that goes just move up.
        HashSet<AiJobItemViewModel> kept = [.. desired];
        for (int index = _jobs.Count - 1; index >= 0; index--)
        {
            AiJobItemViewModel stale = _jobs[index];
            if (kept.Contains(stale)) continue;

            _jobs.RemoveAt(index);
            stale.Dispose();
        }

        for (int index = 0; index < desired.Count; index++)
        {
            AiJobItemViewModel item = desired[index];
            if (index < _jobs.Count && ReferenceEquals(_jobs[index], item))
                continue;

            int oldIndex = _jobs.IndexOf(item);
            if (oldIndex >= 0)
            {
                _jobs.Move(oldIndex, index);
            }
            else
            {
                _jobs.Insert(index, item);
            }
        }
    }

    private IDisposable? TryBeginOperation(AiJobItemViewModel item)
    {
        lock (_lifetimeGate)
        {
            if (_isDisposed)
                return null;

            IDisposable? operation = item.TryBeginOperation();
            if (operation is not null)
            {
                _operationError = null;
                UpdateVisibleError();
            }
            return operation;
        }
    }

    private void SetOperationError(string? error)
    {
        lock (_lifetimeGate)
        {
            if (_isDisposed)
                return;

            _operationError = error;
            UpdateVisibleError();
        }
    }

    private void UpdateVisibleError()
    {
        Error.Value = IsAuthenticationRequired.Value
            ? Strings.AiAuthenticationRequired
            : _operationError ?? _snapshotError;
    }
}
