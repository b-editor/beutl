using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Reactive;
using System.Reactive.Disposables;
using Beutl.Api.Objects;
using Reactive.Bindings;
using Refit;

namespace Beutl.Api.Services;

public sealed record AiJobMonitorSnapshot(
    ImmutableArray<AiJob> Jobs,
    string? NextCursor,
    bool IsLoading,
    Exception? Error)
{
    public static AiJobMonitorSnapshot Empty { get; } = new([], null, false, null);
}

internal sealed class AiJobMonitor : IAiJobMonitor, IDisposable
{
    private readonly record struct AuthenticationContext(
        AuthenticatedUser Owner,
        long Version,
        CancellationToken Token);

    private readonly IAiJobClient _client;
    private readonly IAiJobKindRegistry _jobKinds;
    private readonly BeutlApiApplication _application;
    private readonly TimeSpan _pollInterval;
    private readonly Func<TimeSpan, CancellationToken, Task> _retryDelay;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly object _pollingGate = new();
    private readonly object _stateGate = new();
    private readonly ReactivePropertySlim<AiJobMonitorSnapshot> _snapshot =
        new(AiJobMonitorSnapshot.Empty);
    private readonly ReadOnlyReactivePropertySlim<AiJobMonitorSnapshot> _readOnlySnapshot;
    private readonly CompositeDisposable _subscriptions = [];
    private AuthenticatedUser? _authenticationOwner;
    private CancellationTokenSource? _authenticationCts;
    private CancellationTokenSource? _pollingCts;
    private Task? _pollingCancellation;
    private long _authenticationVersion;
    private int _loadedPageCount;
    private int _pollingLeases;
    private readonly HashSet<long> _scheduledRetryVersions = [];
    private volatile bool _disposed;

    internal AiJobMonitor(
        BeutlApiApplication application,
        IAiJobClient client,
        IAiJobKindRegistry jobKinds,
        IObservable<Unit> jobChanges,
        TimeSpan pollInterval,
        Func<TimeSpan, CancellationToken, Task>? retryDelay = null)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(jobKinds);
        ArgumentNullException.ThrowIfNull(jobChanges);
        if (pollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pollInterval));

        _application = application;
        _client = client;
        _jobKinds = jobKinds;
        _pollInterval = pollInterval;
        _retryDelay = retryDelay ?? Task.Delay;
        _readOnlySnapshot = _snapshot.ToReadOnlyReactivePropertySlim(AiJobMonitorSnapshot.Empty);
        _subscriptions.Add(jobChanges.Subscribe(HandleJobsChanged));
        _subscriptions.Add(application.AuthenticatedUser.Subscribe(HandleAuthenticatedUserChanged));
    }

    public IReadOnlyReactiveProperty<AiJobMonitorSnapshot> Snapshot => _readOnlySnapshot;

    public IDisposable AcquirePolling()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_pollingGate)
        {
            _pollingLeases++;
        }

        EnsurePolling();
        if (!GetSnapshot().IsLoading)
        {
            RequestRefreshForCurrentAuthentication();
        }

        return Disposable.Create(ReleasePolling);
    }

    public Task RefreshAsync(CancellationToken cancellationToken)
        => RefreshCoreAsync(append: false, cancellationToken);

    public Task LoadNextPageAsync(CancellationToken cancellationToken)
        => RefreshCoreAsync(append: true, cancellationToken);

    // For tests: one polling refresh under the current sign-in, as the poll timer runs it.
    internal Task RefreshPollingAsync(CancellationToken cancellationToken)
        => RefreshCoreAsync(append: false, cancellationToken, preserveLoadedTail: true);

    private Task RefreshPollingAsync(AuthenticationContext authentication, CancellationToken cancellationToken)
        => RefreshCoreAsync(append: false, cancellationToken, preserveLoadedTail: true, capturedAuthentication: authentication);

    public void Dispose()
    {
        CancellationTokenSource? authenticationCts;
        lock (_stateGate)
        {
            if (_disposed)
                return;

            _disposed = true;
            authenticationCts = _authenticationCts;
            _authenticationOwner = null;
            _authenticationCts = null;
        }

        authenticationCts?.Cancel();
        CancelPollingIfUnneeded();
        _subscriptions.Dispose();
        _readOnlySnapshot.Dispose();
        _snapshot.Dispose();
        authenticationCts?.Dispose();
    }

    private async Task RefreshCoreAsync(
        bool append,
        CancellationToken cancellationToken,
        bool preserveLoadedTail = false,
        AuthenticationContext? capturedAuthentication = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (capturedAuthentication is not { } authentication
            && !TryGetAuthenticationContext(out authentication, requireExpectedUser: !preserveLoadedTail))
        {
            SetAuthenticationRequiredSnapshot();
            return;
        }

        var (expectedOwner, expectedVersion, authenticationToken) = authentication;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            authenticationToken);
        CancellationToken token = linkedCts.Token;
        bool gateEntered = false;
        try
        {
            using IDisposable scope = AiAuthenticatedRequestScope.Enter(expectedOwner);
            await _refreshGate.WaitAsync(token);
            gateEntered = true;
            token.ThrowIfCancellationRequested();

            if (!TryBeginRefresh(
                    expectedOwner,
                    expectedVersion,
                    append,
                    out AiJobMonitorSnapshot? previous,
                    out int previousLoadedPageCount,
                    out string? cursor))
            {
                return;
            }

            try
            {
                (ImmutableArray<AiJob> jobs, string? nextCursor, int loadedPageCount) = await LoadJobsAsync(
                    cursor,
                    append,
                    preserveLoadedTail,
                    previous,
                    previousLoadedPageCount,
                    token);
                PublishIfCurrent(
                    expectedOwner,
                    expectedVersion,
                    new AiJobMonitorSnapshot(
                        jobs,
                        nextCursor,
                        false,
                        null),
                    loadedPageCount);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                PublishIfCurrent(expectedOwner, expectedVersion, previous with { IsLoading = false });

                if (cancellationToken.IsCancellationRequested)
                    throw;
                return;
            }
            catch (Exception ex)
            {
                PublishIfCurrent(expectedOwner, expectedVersion, previous with { IsLoading = false, Error = ex });
                if (!append && previous.Jobs.IsEmpty && IsTransientRefreshFailure(ex))
                    ScheduleRetry(authentication);
            }
        }
        catch (OperationCanceledException) when (
            authenticationToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            if (gateEntered)
            {
                _refreshGate.Release();
            }
        }

        EnsurePolling();
    }

    // Marks the current snapshot as loading; false when the authentication moved on or there is no next page.
    private bool TryBeginRefresh(
        AuthenticatedUser owner,
        long version,
        bool append,
        [NotNullWhen(true)] out AiJobMonitorSnapshot? previous,
        out int previousLoadedPageCount,
        out string? cursor)
    {
        lock (_stateGate)
        {
            previous = null;
            previousLoadedPageCount = 0;
            cursor = null;
            if (!IsCurrentAuthentication(owner, version))
                return false;

            previous = _snapshot.Value;
            previousLoadedPageCount = _loadedPageCount;
            cursor = append ? previous.NextCursor : null;
            if (append && cursor is null)
                return false;

            _snapshot.Value = previous with { IsLoading = true, Error = null };
            return true;
        }
    }

    private async Task<(ImmutableArray<AiJob> Jobs, string? NextCursor, int LoadedPageCount)> LoadJobsAsync(
        string? cursor,
        bool append,
        bool preserveLoadedTail,
        AiJobMonitorSnapshot previous,
        int previousLoadedPageCount,
        CancellationToken token)
    {
        AiJobPage page = await _client.GetPageAsync(new AiJobPageRequest(cursor), token);
        if (preserveLoadedTail)
        {
            return await RefreshLoadedPagesAsync(
                page,
                Math.Max(1, previousLoadedPageCount),
                token);
        }

        return (
            MergeJobs(append ? previous.Jobs : [], page.Jobs),
            page.NextCursor,
            append ? previousLoadedPageCount + 1 : 1);
    }

    // A refresh that finishes after the authentication changed must not publish into the new session.
    private void PublishIfCurrent(
        AuthenticatedUser owner,
        long version,
        AiJobMonitorSnapshot snapshot,
        int? loadedPageCount = null)
    {
        lock (_stateGate)
        {
            if (IsCurrentAuthentication(owner, version))
            {
                if (loadedPageCount is { } pageCount)
                    _loadedPageCount = pageCount;
                _snapshot.Value = snapshot;
            }
        }
    }

    private void ScheduleRetry(AuthenticationContext authentication)
    {
        var (owner, authenticationVersion, authenticationToken) = authentication;
        lock (_stateGate)
        {
            if (_disposed || !_scheduledRetryVersions.Add(authenticationVersion))
                return;
        }

        _ = Task.Run(async () =>
        {
            using IDisposable scope = AiAuthenticatedRequestScope.Enter(owner);
            bool releasedSchedule = false;
            try
            {
                await _retryDelay(_pollInterval, authenticationToken);
                lock (_stateGate)
                {
                    _scheduledRetryVersions.Remove(authenticationVersion);
                }
                releasedSchedule = true;
                if (IsCurrentAuthentication(owner, authenticationVersion))
                    await RefreshCoreAsync(append: false, authenticationToken, capturedAuthentication: authentication);
            }
            catch (OperationCanceledException) when (authenticationToken.IsCancellationRequested)
            {
            }
            catch (AuthenticationRequiredException) when (!IsCurrentAuthentication(owner, authenticationVersion))
            {
            }
            finally
            {
                if (!releasedSchedule)
                {
                    lock (_stateGate)
                    {
                        _scheduledRetryVersions.Remove(authenticationVersion);
                    }
                }
            }
        }, CancellationToken.None);
    }

    private static bool IsTransientRefreshFailure(Exception exception)
        => exception switch
        {
            TaskCanceledException => true,
            TimeoutException => true,
            HttpRequestException { StatusCode: null } => true,
            HttpRequestException { StatusCode: { } status } => IsRetryableStatus(status),
            ApiException apiException => IsRetryableStatus(apiException.StatusCode),
            _ => false,
        };

    private static bool IsRetryableStatus(HttpStatusCode status)
        => status is HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests
            || (int)status >= 500;

    private static ImmutableArray<AiJob> MergeJobs(
        IEnumerable<AiJob> existing,
        IEnumerable<AiJob> incoming)
    {
        var result = new List<AiJob>();
        var indices = new Dictionary<AiJobId, int>();
        foreach (AiJob job in existing.Concat(incoming))
        {
            if (indices.TryGetValue(job.Id, out int index))
            {
                result[index] = job;
            }
            else
            {
                indices.Add(job.Id, result.Count);
                result.Add(job);
            }
        }

        return result.ToImmutableArray();
    }

    private async Task<(ImmutableArray<AiJob> Jobs, string? NextCursor, int PageCount)>
        RefreshLoadedPagesAsync(
            AiJobPage firstPage,
            int pageCount,
            CancellationToken cancellationToken)
    {
        // Re-read exactly the depth the person loaded. A new leading job can push the
        // previous oldest item behind that boundary; retaining every absent old item
        // instead would also retain jobs the server deleted, with no way to distinguish them.
        ImmutableArray<AiJob> jobs = MergeJobs([], firstPage.Jobs);
        string? nextCursor = firstPage.NextCursor;
        int refreshedPages = 1;
        while (refreshedPages < pageCount && nextCursor is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AiJobPage page = await _client.GetPageAsync(
                new AiJobPageRequest(nextCursor),
                cancellationToken);
            jobs = MergeJobs(jobs, page.Jobs);
            nextCursor = page.NextCursor;
            refreshedPages++;
        }

        return (jobs, nextCursor, refreshedPages);
    }

    private bool ShouldPoll(AiJob job)
    {
        try
        {
            return _jobKinds.GetStatus(job).ShouldPoll;
        }
        catch
        {
            return false;
        }
    }

    // Snapshot subscribers run under _stateGate, so the paths that hold _pollingGate read the immutable snapshot without it.
    private AiJobMonitorSnapshot GetSnapshot() => _snapshot.Value;

    private void HandleJobsChanged(Unit value)
        => RequestRefreshForCurrentAuthentication();

    private void HandleAuthenticatedUserChanged(AuthenticatedUser? user)
    {
        CancellationTokenSource? previousCts;
        CancellationTokenSource? nextCts = user is null ? null : new CancellationTokenSource();
        lock (_stateGate)
        {
            if (_disposed)
            {
                nextCts?.Dispose();
                return;
            }

            previousCts = _authenticationCts;
            _authenticationOwner = user;
            _authenticationCts = nextCts;
            _authenticationVersion++;
            _loadedPageCount = 0;
            _snapshot.Value = user is null
                ? CreateAuthenticationRequiredSnapshot()
                : AiJobMonitorSnapshot.Empty with { IsLoading = true };
        }

        previousCts?.Cancel();
        previousCts?.Dispose();
        if (user is not null)
        {
            RequestRefreshForCurrentAuthentication();
            EnsurePolling();
        }
        else
        {
            CancelPollingIfUnneeded();
        }
    }

    private void RequestRefreshForCurrentAuthentication()
    {
        if (TryGetAuthenticationContext(out AuthenticationContext authentication))
            _ = RefreshFromNotificationAsync(authentication);
    }

    private async Task RefreshFromNotificationAsync(AuthenticationContext authentication)
    {
        try
        {
            await RefreshPollingAsync(authentication, authentication.Token);
        }
        catch (OperationCanceledException) when (authentication.Token.IsCancellationRequested)
        {
        }
    }

    private bool TryGetAuthenticationContext(
        out AuthenticationContext authentication,
        bool requireExpectedUser = false)
    {
        lock (_stateGate)
        {
            AuthenticatedUser? owner = _application.AuthenticatedUser.Value;
            if (requireExpectedUser)
                AiAuthenticatedRequestScope.RequireExpectedUser(owner);

            // The observable can expose the next user before its notification updates the token.
            if (_disposed || owner is null || !ReferenceEquals(owner, _authenticationOwner) || _authenticationCts is null)
            {
                authentication = default;
                return false;
            }

            authentication = new AuthenticationContext(owner, _authenticationVersion, _authenticationCts.Token);
            return true;
        }
    }

    private bool IsCurrentAuthentication(AuthenticatedUser owner, long authenticationVersion)
        => !_disposed
            && _authenticationCts is not null
            && _authenticationVersion == authenticationVersion
            && ReferenceEquals(_application.AuthenticatedUser.Value, owner);

    private void SetAuthenticationRequiredSnapshot()
    {
        lock (_stateGate)
        {
            if (!_disposed && _application.AuthenticatedUser.Value is null)
            {
                _loadedPageCount = 0;
                _snapshot.Value = CreateAuthenticationRequiredSnapshot();
            }
        }
    }

    private static AiJobMonitorSnapshot CreateAuthenticationRequiredSnapshot()
        => AiJobMonitorSnapshot.Empty with { Error = new AuthenticationRequiredException() };

    private void ReleasePolling()
    {
        lock (_pollingGate)
        {
            if (_pollingLeases == 0)
                return;
            _pollingLeases--;
        }

        CancelPollingIfUnneeded();
    }

    private void EnsurePolling()
    {
        if (!TryGetAuthenticationContext(out AuthenticationContext authentication))
            return;

        lock (_pollingGate)
        {
            if (_pollingCts is not null || IsPollingUnneeded_NoLock())
            {
                return;
            }

            var cancellationTokenSource =
                CancellationTokenSource.CreateLinkedTokenSource(authentication.Token);
            _pollingCts = cancellationTokenSource;
            _ = RunPollingAsync(authentication, cancellationTokenSource);
        }
    }

    private void CancelPollingIfUnneeded()
    {
        lock (_pollingGate)
        {
            if (IsPollingUnneeded_NoLock())
            {
                // Request cancellation under the gate without running callbacks there.
                _pollingCancellation ??= _pollingCts?.CancelAsync();
            }
        }
    }

    // Callers hold _pollingGate.
    private bool IsPollingUnneeded_NoLock()
        => _disposed || (_pollingLeases == 0 && !GetSnapshot().Jobs.Any(ShouldPoll));

    private async Task RunPollingAsync(
        AuthenticationContext authentication,
        CancellationTokenSource cancellationTokenSource)
    {
        try
        {
            using IDisposable scope = AiAuthenticatedRequestScope.Enter(authentication.Owner);
            await PollActiveJobsAsync(authentication, cancellationTokenSource.Token);
        }
        finally
        {
            Task? cancellation;
            lock (_pollingGate)
            {
                cancellation = _pollingCancellation;
                _pollingCts = null;
                _pollingCancellation = null;
            }

            try
            {
                if (cancellation is not null)
                    await cancellation.ConfigureAwait(false);
            }
            finally
            {
                cancellationTokenSource.Dispose();
                EnsurePolling();
            }
        }
    }

    private bool ShouldKeepPolling()
    {
        lock (_pollingGate)
        {
            return !IsPollingUnneeded_NoLock();
        }
    }

    private bool HasPollingLease()
    {
        lock (_pollingGate)
        {
            return _pollingLeases > 0;
        }
    }

    private async Task PollActiveJobsAsync(AuthenticationContext authentication, CancellationToken cancellationToken)
    {
        while (ShouldKeepPolling())
        {
            try
            {
                await Task.Delay(_pollInterval, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            AiJobMonitorSnapshot snapshot = GetSnapshot();
            if (snapshot.Error is AuthenticationRequiredException)
                continue;

            ImmutableArray<AiJob> pollingJobs = snapshot.Jobs.Where(ShouldPoll).ToImmutableArray();
            foreach (AiJob job in pollingJobs)
            {
                if (!_jobKinds.TryGetRefreshHandler(job.Kind, out IAiJobRefreshHandler? refreshHandler))
                {
                    continue;
                }

                try
                {
                    await refreshHandler.RefreshAsync(job, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (AuthenticationRequiredException)
                {
                    break;
                }
                catch
                {
                }
            }

            if (pollingJobs.Length > 0 || HasPollingLease() || snapshot.Error is not null)
            {
                await RefreshPollingAsync(authentication, cancellationToken);
            }
        }
    }
}
