using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

internal sealed record SharedMediaPushFailure(string Name, string Location, IReadOnlyList<string> Files, string Reason);

// Commits and pushes the media a project uses in its shared media folders, and pulls those folders when a project
// reports their files missing. One repository is operated on at a time for each folder.
internal sealed class SharedMediaRepositoryService : IDisposable
{
    private static readonly TimeSpan PullInterval = TimeSpan.FromMinutes(10);

    private readonly GitInstallationLocator _installation;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger = Log.CreateLogger<SharedMediaRepositoryService>();
    private readonly object _locationLock = new();
    private readonly Dictionary<string, SemaphoreSlim> _locationGates = new(
        StringComparer.FromComparison(PathBoundary.Comparison)
    );
    private readonly Dictionary<string, Task<bool>> _inFlightPulls = new(
        StringComparer.FromComparison(PathBoundary.Comparison)
    );
    private readonly Dictionary<string, DateTimeOffset> _lastPullAttempts = new(
        StringComparer.FromComparison(PathBoundary.Comparison)
    );
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;

    public SharedMediaRepositoryService(GitInstallationLocator installation, TimeProvider? timeProvider = null)
    {
        _installation = installation ?? throw new ArgumentNullException(nameof(installation));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    // Test seam: reports each folder whose remote is actually pulled.
    internal Action<string>? PullAttemptedForTesting { get; set; }

    public async Task<IReadOnlyList<SharedMediaPushFailure>> PublishAsync(
        IReadOnlyList<SharedMediaFileGroup> groups,
        string? projectRepositoryRoot,
        IProgress<string>? progress,
        CancellationToken ct,
        string? projectName = null
    )
    {
        ArgumentNullException.ThrowIfNull(groups);
        var failures = new List<SharedMediaPushFailure>();
        foreach (SharedMediaFileGroup group in groups)
        {
            ct.ThrowIfCancellationRequested();
            SharedMediaPushFailure? failure = await PublishGroupAsync(
                    group,
                    projectRepositoryRoot,
                    projectName,
                    progress,
                    ct
                )
                .ConfigureAwait(false);
            if (failure is not null)
                failures.Add(failure);
        }

        return failures;
    }

    public async Task<bool> PullIfStaleAsync(string location, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(location))
            return false;

        string key;
        try
        {
            key = NormalizeLocation(location);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        Task<bool> pull;
        TaskCompletionSource<bool>? completion = null;
        CancellationToken lifetime = default;
        lock (_locationLock)
        {
            if (_disposed)
                return false;
            if (_inFlightPulls.TryGetValue(key, out Task<bool>? running))
            {
                pull = running;
            }
            else
            {
                if (
                    _lastPullAttempts.TryGetValue(key, out DateTimeOffset last)
                    && _timeProvider.GetUtcNow() - last < PullInterval
                )
                {
                    return false;
                }

                completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                pull = completion.Task;
                _inFlightPulls[key] = pull;
                lifetime = _lifetime.Token;
            }
        }

        // Every scan that waits for the folder shares the pull, so it runs as long as the service does: a caller's token
        // only ends that caller's wait, and closing one tab does not stop the pull another tab waits for.
        if (completion is not null)
            _ = RunPullAsync(key, location, completion, lifetime);

        return await pull.WaitAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_locationLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _lifetime.Cancel();
            foreach (SemaphoreSlim gate in _locationGates.Values)
                gate.Dispose();
            _locationGates.Clear();
            _inFlightPulls.Clear();
            _lastPullAttempts.Clear();
        }

        _lifetime.Dispose();
    }

    private async Task RunPullAsync(
        string key,
        string location,
        TaskCompletionSource<bool> completion,
        CancellationToken cancellationToken
    )
    {
        bool result = false;
        bool canceled = false;
        try
        {
            result = await PullIfStaleCoreAsync(key, location, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            canceled = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not pull shared media folder at {Location}.", location);
        }
        finally
        {
            lock (_locationLock)
            {
                if (
                    _inFlightPulls.TryGetValue(key, out Task<bool>? running)
                    && ReferenceEquals(running, completion.Task)
                )
                {
                    _inFlightPulls.Remove(key);
                }
            }

            if (canceled)
                completion.TrySetCanceled(cancellationToken);
            else
                completion.TrySetResult(result);
        }
    }

    private async Task<bool> PullIfStaleCoreAsync(string key, string location, CancellationToken cancellationToken)
    {
        SemaphoreSlim gate = GetLocationGate(key);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A folder that is no repository is checked as seldom as one that is pulled: every scan of a project with
            // missing files would start Git otherwise.
            lock (_locationLock)
            {
                _lastPullAttempts[key] = _timeProvider.GetUtcNow();
            }

            using SharedMediaRepository? repository = await SharedMediaRepository
                .OpenAsync(_installation, location, cancellationToken)
                .ConfigureAwait(false);
            if (repository is null || !repository.IsRepositoryTop)
                return false;
            if (await repository.GetRemoteAsync(cancellationToken).ConfigureAwait(false) is null)
                return false;

            PullAttemptedForTesting?.Invoke(location);
            RemoteOpResult result = await repository.PullAsync(progress: null, cancellationToken).ConfigureAwait(false);
            if (result is RemoteOpResult.Success)
                return true;

            _logger.LogWarning(
                "Pulling shared media folder at {Location} failed: {Reason}",
                location,
                VersionControlTabViewModel.GetRemoteResultMessage(result)
            );
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Pulling shared media folder at {Location} failed.", location);
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<SharedMediaPushFailure?> PublishGroupAsync(
        SharedMediaFileGroup group,
        string? projectRepositoryRoot,
        string? projectName,
        IProgress<string>? progress,
        CancellationToken cancellationToken
    )
    {
        try
        {
            string key = NormalizeLocation(group.Location);
            SemaphoreSlim gate = GetLocationGate(key);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await PublishGroupCoreAsync(
                        group,
                        projectRepositoryRoot,
                        projectName,
                        progress,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not publish shared media folder {Name} at {Location}.",
                group.Name,
                group.Location
            );
            return new SharedMediaPushFailure(group.Name, group.Location, group.Files, ex.Message);
        }
    }

    private async Task<SharedMediaPushFailure?> PublishGroupCoreAsync(
        SharedMediaFileGroup group,
        string? projectRepositoryRoot,
        string? projectName,
        IProgress<string>? progress,
        CancellationToken cancellationToken
    )
    {
        using SharedMediaRepository? repository = await SharedMediaRepository
            .OpenAsync(_installation, group.Location, cancellationToken)
            .ConfigureAwait(false);
        if (repository is null || !repository.IsRepositoryTop)
            return null;
        if (
            projectRepositoryRoot is not null
            && FilePathComparison.AreSameCanonicalPath(repository.RepositoryRoot, projectRepositoryRoot)
        )
        {
            return null;
        }

        if (await repository.GetRemoteAsync(cancellationToken).ConfigureAwait(false) is null)
            return null;

        string message = $"Add media used by {projectName ?? "project"}";
        try
        {
            await repository.CommitFilesAsync(group.Files, message, cancellationToken).ConfigureAwait(false);
        }
        catch (GitIdentityRequiredException)
        {
            if (
                !await AdoptProjectIdentityAsync(repository, projectRepositoryRoot, cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                throw;
            }

            await repository.CommitFilesAsync(group.Files, message, cancellationToken).ConfigureAwait(false);
        }

        // The commit may have had nothing new to record while an earlier one still waits to go.
        RemoteOpResult result = await repository.PushAsync(progress, cancellationToken).ConfigureAwait(false);
        if (result is RemoteOpResult.Success)
            return null;

        return new SharedMediaPushFailure(
            group.Name,
            group.Location,
            group.Files,
            VersionControlTabViewModel.GetRemoteResultMessage(result)
        );
    }

    private async Task<bool> AdoptProjectIdentityAsync(
        SharedMediaRepository media,
        string? projectRepositoryRoot,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(projectRepositoryRoot))
            return false;

        using SharedMediaRepository? projectRepository = await SharedMediaRepository
            .OpenAsync(_installation, projectRepositoryRoot, cancellationToken)
            .ConfigureAwait(false);
        if (projectRepository is null)
            return false;

        GitIdentity? identity = await projectRepository.GetIdentityAsync(cancellationToken).ConfigureAwait(false);
        if (identity is null)
            return false;

        await media.SetLocalIdentityAsync(identity, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private SemaphoreSlim GetLocationGate(string key)
    {
        lock (_locationLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_locationGates.TryGetValue(key, out SemaphoreSlim? gate))
                _locationGates[key] = gate = new SemaphoreSlim(1, 1);
            return gate;
        }
    }

    private static string NormalizeLocation(string location)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
    }
}
