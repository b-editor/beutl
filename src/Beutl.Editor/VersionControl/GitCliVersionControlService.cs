using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.VersionControl;

internal sealed partial class GitCliVersionControlService :
    IProjectVersionControlBackend,
    IProjectRevisionReader
{
    // Offers Beutl's own LFS upload agent to its pushes; see HostedGitLfsTransferAgent.
    private static readonly IReadOnlyList<string> s_lfsUploadAgentOverrides =
        HostedGitLfsTransferAgent.GitConfigArguments(Environment.ProcessPath, Assembly.GetEntryAssembly()?.Location);

    private static readonly GitCommandOptions s_lfsNetworkProgress = GitCommandOptions.Network with
    {
        EnvironmentOverrides = new Dictionary<string, string?> { ["GIT_LFS_FORCE_PROGRESS"] = "1" },
    };

    private static GitCommandOptions NetworkOptions(IProgress<string>? progress)
        => progress is null ? GitCommandOptions.Network : s_lfsNetworkProgress with { StdoutProgress = progress };

    // A repository can restrict which LFS paths are hydrated (lfs.fetchinclude / lfs.fetchexclude).
    // A clone, pull, restore or branch switch has to open the project on its real media, so the Git
    // command that rewrites the files clears those filters: an excluded pointer is copied through
    // unchanged, which would leave pointer text in the work tree where the media belongs.
    // Repository-wide prefetches use the same cleared baseline; project restore narrows the scan
    // with an explicit include or exact subtree.
    private static readonly string[] s_lfsPathFilterOverrides =
    [
        "-c",
        "lfs.fetchinclude=",
        "-c",
        "lfs.fetchexclude=",
    ];

    internal static IReadOnlyList<string> LfsPathFilterOverrides => s_lfsPathFilterOverrides;

    private static readonly UTF8Encoding s_strictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);
    private static readonly byte[] s_utf8Bom = [0xef, 0xbb, 0xbf];

    internal const int MaxDiffBytes = 1024 * 1024;
    internal const string DiffTruncationMarker = "\n--- Diff truncated at 1 MB ---\n";
    private const string OriginRefPrefix = "refs/remotes/origin/";
    private const string LfsQuotaNoticeConfigKeyPrefix = "beutl.lfsQuotaNoticeShown-";
    private const string LargeMediaNoticeConfigKeyPrefix = "beutl.largeMediaNoticeShown-";
    private const string MissingIdentityNoticeConfigKeyPrefix = "beutl.missingIdentityNoticeShown-";
    private const string LfsInstallFailedNoticeConfigKeyPrefix = "beutl.lfsInstallFailedNoticeShown-";
    private const string IgnoredProjectFilesNoticeConfigKeyPrefix = "beutl.ignoredProjectFilesNoticeShown-";
    private static readonly string[] s_lfsHookNames = ["pre-push", "post-checkout", "post-commit", "post-merge"];
    private const string ManagedLfsBeginMarker = "# BEGIN BEUTL MANAGED LFS";
    private const string ManagedLfsEndMarker = "# END BEUTL MANAGED LFS";
    private const int MaxIgnoredProjectFileOutputBytes = 64 * 1024;
    private const int MaxLfsAttributeOutputBytes = 256 * 1024;
    private const int MaxLfsFetchOutputBytes = 64 * 1024;
    private const int MaxLfsPruneOutputBytes = 64 * 1024;
    private const int MaxLfsObjectListOutputBytes = 4 * 1024 * 1024;
    private const int MaxLfsPurgeHistoryOutputBytes = 64 * 1024 * 1024;
    private const int MaxLfsPurgeTreeOutputBytes = 64 * 1024 * 1024;
    private const int MaxLfsPurgeGitOutputBytes = 4 * 1024 * 1024;
    private const int MaxLfsPointerCandidates = 256;

    private static readonly string[] s_textAttributeLines =
    [
        .. ProjectPathRules.DocumentAttributeLines,
        // The media fingerprints a scene keeps in its folder and the palettes a project keeps beside its file; without
        // a slash, a pattern matches in every folder.
        $"{Beutl.ProjectSystem.MediaFingerprintFile.FileName} text eol=lf",
        $"*{ProjectColorPaletteFile.Suffix} text eol=lf",
        ".gitignore text eol=lf",
        ".gitattributes text eol=lf",
    ];

    // Stable union of the existing policy, Engine built-in decoders, the FFmpeg and
    // MF/AVF decoders, and SharedFilePickerOptions.OpenImage. Do not derive this from
    // DecoderRegistry: repository attributes must not vary with platform or extension load state.
    private static readonly string[] s_supportedMediaExtensions =
    [
        ".mp4",
        ".mov",
        ".mkv",
        ".avi",
        ".wmv",
        ".flv",
        ".webm",
        ".wav",
        ".mp3",
        ".flac",
        ".aac",
        ".m4a",
        ".ogg",
        ".opus",
        ".wma",
        ".png",
        ".jpg",
        ".jpeg",
        ".gif",
        ".bmp",
        ".webp",
        ".tiff",
        ".tif",
        // Engine built-in decoder additions.
        ".wave",
        ".apng",
        // FFmpeg decoder additions.
        ".264",
        ".mpeg",
        ".ts",
        ".mts",
        ".m2ts",
        // Media Foundation and AVFoundation decoder additions.
        ".sami",
        ".smi",
        ".m4v",
        ".adts",
        ".asf",
        ".3gp",
        ".3gp2",
        ".3gpp",
        // SharedFilePickerOptions.OpenImage additions.
        ".ico",
        ".wbmp",
        ".pkm",
        ".ktx",
        ".astc",
        ".dng",
        ".heif",
        ".avif",
        ".svg",
    ];

    private static readonly string[] s_lfsAttributeLines =
        s_supportedMediaExtensions
            .Select(static extension =>
                $"**/*{ProjectPathRules.CreateCaseInsensitiveGlob(extension)} "
                + "filter=lfs diff=lfs merge=lfs -text")
            .ToArray();

    private static readonly HashSet<string> s_mediaExtensions = new(
        s_supportedMediaExtensions,
        StringComparer.OrdinalIgnoreCase);

    private static readonly string[] s_repositoryOperationRefs =
    [
        "MERGE_HEAD",
        "CHERRY_PICK_HEAD",
        "REVERT_HEAD",
        "rebase-merge",
        "rebase-apply",
        "sequencer",
    ];

    private readonly GitInstallationLocator _installationLocator;
    private readonly Func<string, IGitCliRunner> _runnerFactory;
    private readonly Func<bool> _isWorktreeMutationAllowed;
    // The LFS setting the last hygiene run applied, which tells a change made while the project is
    // open apart from a machine where LFS was never on.
    private bool? _lastLfsRequested;
    private bool _hygieneDeferred;
    // An empty ignored-files listing is not repeated until the project opens again.
    private bool _ignoredProjectFilesListedEmpty;
    private readonly Func<VersionControlPolicyNotice, CancellationToken, Task>? _policyNoticeSink;
    private readonly Func<CancellationToken, Task<GitIdentity?>>? _identityRequest;
    private readonly Action<Action> _statusNotificationScheduler;
    private readonly Action<Action> _lockNotificationScheduler;
    private readonly ILogger _logger;
    private readonly bool _createWatcherWhenRepositoryAvailable;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    // Stops the watcher's status read, which no caller can cancel, once retirement starts.
    private readonly CancellationTokenSource _retirementCancellation = new();
    private readonly object _lifetimeSync = new();
    private readonly object _runtimeSync = new();
    private readonly ConcurrentQueue<WorkspaceStatus> _statusNotifications = new();
    private RepositoryWatcher? _watcher;
    private GitAvailability? _cachedAvailability;
    private IGitCliRunner? _runner;
    private Task<CommitResult?>? _retirementTask;
    private int _configurationRevision;
    private int _lifetimeState;
    private int _resourcesDisposed;
    private int _statusNotificationDrainScheduled;
    private int _watcherRefreshPending;
    private int _watcherRefreshScheduled;
    private long _statusNotificationSequence;
    private int _watcherRefreshInvalidated;

    internal GitCliVersionControlService(
        GitInstallationLocator installationLocator,
        RepositoryInfo? repository,
        Func<bool> isWorktreeMutationAllowed,
        Func<VersionControlPolicyNotice, CancellationToken, Task>? policyNoticeSink = null,
        Func<CancellationToken, Task<GitIdentity?>>? identityRequest = null)
        : this(
            installationLocator,
            repository,
            watcher: null,
            static gitPath => new GitCliRunner(gitPath),
            createWatcherWhenRepositoryAvailable: true,
            isWorktreeMutationAllowed: isWorktreeMutationAllowed,
            policyNoticeSink: policyNoticeSink,
            identityRequest: identityRequest,
            statusNotificationScheduler: null,
            lockNotificationScheduler: null,
            logger: null)
    {
    }

    internal GitCliVersionControlService(
        GitInstallationLocator installationLocator,
        RepositoryInfo? repository,
        RepositoryWatcher? watcher,
        Func<string, IGitCliRunner> runnerFactory,
        ILogger? logger = null,
        Func<VersionControlPolicyNotice, CancellationToken, Task>? policyNoticeSink = null,
        Action<Action>? statusNotificationScheduler = null,
        Action<Action>? lockNotificationScheduler = null,
        Func<CancellationToken, Task<GitIdentity?>>? identityRequest = null,
        Func<bool>? isWorktreeMutationAllowed = null)
        : this(
            installationLocator,
            repository,
            watcher,
            runnerFactory,
            createWatcherWhenRepositoryAvailable: false,
            isWorktreeMutationAllowed: isWorktreeMutationAllowed ?? (static () => true),
            policyNoticeSink,
            identityRequest: identityRequest,
            statusNotificationScheduler: statusNotificationScheduler,
            lockNotificationScheduler: lockNotificationScheduler,
            logger: logger)
    {
    }

    private GitCliVersionControlService(
        GitInstallationLocator installationLocator,
        RepositoryInfo? repository,
        RepositoryWatcher? watcher,
        Func<string, IGitCliRunner> runnerFactory,
        bool createWatcherWhenRepositoryAvailable,
        Func<bool> isWorktreeMutationAllowed,
        Func<VersionControlPolicyNotice, CancellationToken, Task>? policyNoticeSink,
        Func<CancellationToken, Task<GitIdentity?>>? identityRequest,
        Action<Action>? statusNotificationScheduler,
        Action<Action>? lockNotificationScheduler,
        ILogger? logger)
    {
        _installationLocator = installationLocator
                               ?? throw new ArgumentNullException(nameof(installationLocator));
        if (watcher is not null && repository is null)
        {
            throw new ArgumentException(
                "A watcher can only be supplied for an associated repository.",
                nameof(watcher));
        }

        Repository = repository;
        _watcher = watcher;
        _runnerFactory = runnerFactory ?? throw new ArgumentNullException(nameof(runnerFactory));
        _isWorktreeMutationAllowed = isWorktreeMutationAllowed
                                     ?? throw new ArgumentNullException(
                                         nameof(isWorktreeMutationAllowed));
        _policyNoticeSink = policyNoticeSink;
        _identityRequest = identityRequest;
        _statusNotificationScheduler = statusNotificationScheduler ?? QueueOnThreadPool;
        _lockNotificationScheduler = lockNotificationScheduler ?? QueueOnThreadPool;
        _logger = logger ?? Log.CreateLogger<GitCliVersionControlService>();
        _createWatcherWhenRepositoryAvailable = createWatcherWhenRepositoryAvailable;
        if (_watcher is not null)
        {
            _watcher.Changed += OnRepositoryChanged;
        }
        else
        {
            TryEnsureWatcher();
        }

        _installationLocator.Config.ConfigurationChanged += OnVersionControlConfigChanged;
    }

    public RepositoryInfo? Repository { get; private set; }

    public RepositoryLockInfo? RecoverableLock { get; private set; }

    public Exception? RepositoryWatcherFailure { get; private set; }

    public event EventHandler<WorkspaceStatus>? StatusChanged;

    public event EventHandler<RepositoryLockInfo>? RecoverableLockAvailable;

    public Task<GitAvailability> GetAvailabilityAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            async () => (await GetGitRuntimeCoreAsync(cancellationToken).ConfigureAwait(false)).Availability,
            cancellationToken);
    }

    public Task<RepositoryInfo?> DiscoverRepositoryAsync(
        string projectRoot,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        return RunSerializedAsync(
            async () =>
            {
                IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken)
                    .ConfigureAwait(false);
                return await DiscoverRepositoryCoreAsync(projectRoot, runner, cancellationToken)
                    .ConfigureAwait(false);
            },
            cancellationToken);
    }

    public Task InitializeAsync(InitOptions options, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(options);
        return RunSerializedAsync(
            () => InitializeCoreAsync(options, cancellationToken),
            cancellationToken);
    }

    public Task EnsureRepositoryHygieneAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            () => EnsureRepositoryHygieneSerializedCoreAsync(cancellationToken),
            cancellationToken);
    }

    public Task<LfsPruneResult> PruneLfsFilesAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            () => PruneLfsFilesCoreAsync(cancellationToken),
            cancellationToken);
    }

    public Task<LfsPurgePreview> PreviewUnusedLfsFilesAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            () => PreviewUnusedLfsFilesCoreAsync(progress, cancellationToken),
            cancellationToken);
    }

    public Task<LfsPurgeResult> PurgeUnusedLfsFilesAsync(
        LfsPurgePreview preview,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(preview);
        return RunSerializedAsync(
            () => PurgeUnusedLfsFilesCoreAsync(preview, progress, cancellationToken),
            cancellationToken);
    }

    public Task<bool> HasVersionTrackingOptInAsync(
        RepositoryInfo repository,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(repository);
        return RunSerializedAsync(
            () => HasVersionTrackingOptInCoreAsync(repository, cancellationToken),
            cancellationToken);
    }

    public Task<bool> HasCheckedOutCommitAsync(
        RepositoryInfo repository,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(repository);
        return RunSerializedAsync(
            () => HasCheckedOutCommitCoreAsync(repository, cancellationToken),
            cancellationToken);
    }

    public Task<CommitResult> CommitAllAsync(
        string message,
        SnapshotKind kind,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return RunSerializedAsync(
            () => CommitAllCoreAsync(message, kind, cancellationToken),
            cancellationToken);
    }

    public Task<WorkspaceStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            async () => (await GetStatusCoreAsync(cancellationToken).ConfigureAwait(false)) with
            {
                NotificationSequence = Volatile.Read(ref _statusNotificationSequence),
            },
            cancellationToken);
    }

    public Task<CommitResult> CommitNonInteractiveAsync(string message, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return RunSerializedAsync(
            () => CommitAllCoreAsync(message, SnapshotKind.Manual, cancellationToken, allowSigning: false),
            cancellationToken);
    }

    public Task<IReadOnlyList<CommitInfo>> GetHistoryAsync(
        int skip,
        int take,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        return RunSerializedAsync(
            () => GetHistoryCoreAsync(skip, take, cancellationToken),
            cancellationToken);
    }

    public Task<IReadOnlyList<FileChange>> GetCommitFilesAsync(
        string sha,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        GitRevisionValidator.ValidateCommitId(sha, nameof(sha));
        return RunSerializedAsync(
            () => GetCommitFilesCoreAsync(sha, cancellationToken),
            cancellationToken);
    }

    public Task<string> GetDiffAsync(
        string sha,
        string? path,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        GitRevisionValidator.ValidateCommitId(sha, nameof(sha));
        return RunSerializedAsync(
            () => GetDiffCoreAsync(sha, path, cancellationToken),
            cancellationToken);
    }

    public Task<IReadOnlyList<BranchInfo>> GetBranchesAsync(
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            () => GetBranchesCoreAsync(cancellationToken),
            cancellationToken);
    }

    public Task<IReadOnlyList<RemoteInfo>> GetRemotesAsync(
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            () => GetRemotesCoreAsync(cancellationToken),
            cancellationToken);
    }

    public Task SetRemoteAsync(
        string url,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        GitRemoteUrl remote = GitRemoteUrl.Parse(url);
        return RunSerializedAsync(
            () => SetRemoteCoreAsync(remote, cancellationToken),
            cancellationToken);
    }

    public Task SetRemoteAsync(
        GitRemoteUrl remote, string? expectedOrigin, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            () => SetRemoteCoreAsync(remote, cancellationToken, verifyOrigin: true, expectedOrigin),
            cancellationToken);
    }

    public Task<RemoteOpResult> PushAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            () => PushCoreAsync(progress, cancellationToken),
            cancellationToken);
    }

    public Task SetLocalIdentityAsync(
        GitIdentity identity,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentException.ThrowIfNullOrWhiteSpace(identity.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(identity.Email);
        return RunSerializedAsync(
            async () =>
            {
                RepositoryInfo repository = GetRepository();
                await EnsureNotConflictedCoreAsync(cancellationToken).ConfigureAwait(false);
                IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
                await SetLocalIdentityCoreAsync(
                        repository,
                        runner,
                        identity,
                        cancellationToken)
                    .ConfigureAwait(false);
            },
            cancellationToken);
    }

    public void Dispose()
    {
        Task retirement = RetireAsync(finalSnapshot: null);
        if (!retirement.IsCompletedSuccessfully)
        {
            _ = ObserveRetirementAsync(retirement);
        }
    }

    Task<TResult> IProjectVersionControlBackend.ExecuteExclusiveAsync<TResult>(
        Func<IProjectVersionControlTransaction, Task<TResult>> operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ThrowIfDisposed();
        return RunSerializedAsync(
            () => operation(new Transaction(this)),
            cancellationToken,
            runOnThreadPool: false);
    }

    public Task<CommitResult?> RetireAsync(ProjectVersionControlFinalSnapshot? finalSnapshot)
    {
        lock (_lifetimeSync)
        {
            if (_retirementTask is not null)
            {
                return _retirementTask;
            }

            if ((ServiceLifetimeState)_lifetimeState == ServiceLifetimeState.Retired)
            {
                return Task.FromResult<CommitResult?>(null);
            }

            _lifetimeState = (int)ServiceLifetimeState.Retiring;
            _retirementTask = RetireCoreAsync(finalSnapshot);
            return _retirementTask;
        }
    }

    private async Task<CommitResult?> RetireCoreAsync(
        ProjectVersionControlFinalSnapshot? finalSnapshot)
    {
        await Task.Yield();
        _retirementCancellation.Cancel();
        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (finalSnapshot is not null && Repository is not null)
            {
                return await CommitAllCoreAsync(
                        finalSnapshot.Message,
                        finalSnapshot.Kind,
                        CancellationToken.None,
                        presentMissingIdentityNotice: false)
                    .ConfigureAwait(false);
            }

            return null;
        }
        catch (Exception ex)
        {
            CaptureRecoverableLock(ex);
            throw;
        }
        finally
        {
            DisposeResources();
            Volatile.Write(ref _lifetimeState, (int)ServiceLifetimeState.Retired);
            _operationGate.Release();
        }
    }

    private void DisposeResources()
    {
        if (Interlocked.Exchange(ref _resourcesDisposed, 1) != 0)
        {
            return;
        }

        RepositoryWatcher? watcher;
        lock (_lifetimeSync)
        {
            watcher = _watcher;
            _watcher = null;
            if (watcher is not null)
            {
                watcher.Changed -= OnRepositoryChanged;
            }
        }

        watcher?.Dispose();
        _installationLocator.Config.ConfigurationChanged -= OnVersionControlConfigChanged;
    }

    private async Task ObserveRetirementAsync(Task retirement)
    {
        try
        {
            await retirement.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retire the project version-control service.");
        }
    }

    public Task<IReadOnlyList<string>> GetTrackedReservedPathsAsync(
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            async () =>
            {
                RepositoryInfo repository = GetRepository();
                IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken)
                    .ConfigureAwait(false);
                return await GetTrackedReservedPathsCoreAsync(repository, runner, cancellationToken)
                    .ConfigureAwait(false);
            },
            cancellationToken);
    }

    public Task UntrackReservedPathsAsync(
        IReadOnlyList<string> reservedPaths,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(reservedPaths);
        if (reservedPaths.Count == 0)
        {
            return Task.CompletedTask;
        }

        return RunSerializedAsync(
            async () =>
            {
                RepositoryInfo repository = GetRepository();
                IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken)
                    .ConfigureAwait(false);
                await TryUntrackReservedPathsCoreAsync(
                        repository,
                        runner,
                        reservedPaths,
                        cancellationToken)
                    .ConfigureAwait(false);
                await TryQueueStatusChangedCoreAsync(cancellationToken).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    private static string NormalizeGitPath(string path)
        => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;

    private void EnsureWorktreeMutationAllowed()
    {
        if (!_isWorktreeMutationAllowed())
        {
            throw new InvalidOperationException(
                "The project must be closed before changing version-controlled project files.");
        }
    }

    private async Task<IGitCliRunner> GetInstalledRunnerCoreAsync(CancellationToken cancellationToken)
        => (await GetInstalledRuntimeCoreAsync(cancellationToken).ConfigureAwait(false)).Runner;

    private async Task<(GitAvailability Availability, IGitCliRunner Runner)> GetInstalledRuntimeCoreAsync(
        CancellationToken cancellationToken)
    {
        (GitAvailability availability, IGitCliRunner? runner)
            = await GetGitRuntimeCoreAsync(cancellationToken).ConfigureAwait(false);
        if (availability.State != GitAvailabilityState.Installed || runner is null)
        {
            throw new InvalidOperationException("Git is not available.");
        }

        return (availability, runner);
    }

    private RepositoryInfo GetRepository()
    {
        return Repository
               ?? throw new InvalidOperationException(
                   "The project is not associated with a Git repository.");
    }

    private async Task<(GitAvailability Availability, IGitCliRunner? Runner)> GetGitRuntimeCoreAsync(
        CancellationToken cancellationToken)
    {
        while (true)
        {
            int revision;
            lock (_runtimeSync)
            {
                if (_cachedAvailability is not null)
                {
                    return (_cachedAvailability, _runner);
                }

                revision = _configurationRevision;
            }

            GitAvailability availability = await _installationLocator
                .LocateAsync(cancellationToken)
                .ConfigureAwait(false);
            IGitCliRunner? runner = availability.State == GitAvailabilityState.Installed
                                    && availability.GitPath is not null
                ? _runnerFactory(availability.GitPath)
                : null;

            lock (_runtimeSync)
            {
                if (revision != _configurationRevision)
                {
                    continue;
                }

                _cachedAvailability = availability;
                _runner = runner;
                return (availability, runner);
            }
        }
    }

    private async Task<T> RunSerializedAsync<T>(
        Func<Task<T>> operation,
        CancellationToken cancellationToken,
        bool runOnThreadPool = true)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            // The lock probe reads files, so it runs where the operation does.
            Func<Task<T>> probedOperation = () =>
            {
                ForgetRemovedRecoverableLock();
                return operation();
            };
            return await (runOnThreadPool ? Task.Run(probedOperation, cancellationToken) : probedOperation())
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CaptureRecoverableLock(ex);
            throw;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private Task RunSerializedAsync(
        Func<Task> operation,
        CancellationToken cancellationToken)
    {
        return RunSerializedAsync(
            async () =>
            {
                await operation().ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    private void LogWarningBestEffort(Exception exception, string message)
    {
        try
        {
            _logger.LogWarning(exception, message);
        }
        catch
        {
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
    }

    private bool IsDisposed
        => (ServiceLifetimeState)Volatile.Read(ref _lifetimeState) != ServiceLifetimeState.Active;

    private enum ServiceLifetimeState
    {
        Active,
        Retiring,
        Retired,
    }
}
