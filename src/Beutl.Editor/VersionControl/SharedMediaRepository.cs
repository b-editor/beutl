namespace Beutl.Editor.VersionControl;

internal sealed record SharedMediaCommit(string Sha, IReadOnlyList<string> Files);

// Git operations for a shared media folder that is a work tree of its own or lies inside one.
// It owns a GitCliVersionControlService without a repository watcher: a media folder can hold
// large files, and watching it would run git status on every change.
internal sealed class SharedMediaRepository : IDisposable
{
    private readonly GitCliVersionControlService _service;
    private readonly string _repositoryRoot;
    private bool _disposed;

    private SharedMediaRepository(
        GitCliVersionControlService service,
        string location,
        string repositoryRoot)
    {
        _service = service;
        Location = location;
        _repositoryRoot = repositoryRoot;
    }

    public string Location { get; }

    public string RepositoryRoot => _repositoryRoot;

    public bool IsRepositoryTop => FilePathComparison.AreSameCanonicalPath(Location, _repositoryRoot);

    internal static Task<SharedMediaRepository?> OpenAsync(
        GitInstallationLocator installation,
        string location,
        CancellationToken cancellationToken)
        => OpenAsync(installation, location, runnerFactory: null, cancellationToken);

    internal static async Task<SharedMediaRepository?> OpenAsync(
        GitInstallationLocator installation,
        string location,
        Func<string, IGitCliRunner>? runnerFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(installation);
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        string normalizedLocation = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
        if (!Directory.Exists(normalizedLocation))
        {
            return null;
        }

        GitAvailability availability = await installation.LocateAsync(cancellationToken)
            .ConfigureAwait(false);
        if (availability.State != GitAvailabilityState.Installed || availability.GitPath is null)
        {
            return null;
        }

        using GitCliVersionControlService discoveryService =
            CreateService(installation, repository: null, runnerFactory);
        RepositoryInfo? discovered = await discoveryService.DiscoverRepositoryAsync(
                normalizedLocation,
                cancellationToken)
            .ConfigureAwait(false);
        if (discovered is null)
        {
            return null;
        }

        var repository = new RepositoryInfo(discovered.RepoRoot, normalizedLocation);
        GitCliVersionControlService service = CreateService(installation, repository, runnerFactory);
        try
        {
            return new SharedMediaRepository(service, normalizedLocation, repository.RepoRoot);
        }
        catch
        {
            service.Dispose();
            throw;
        }
    }

    internal static Task<SharedMediaRepository> InitializeAsync(
        GitInstallationLocator installation,
        string location,
        GitIdentity? identity,
        CancellationToken cancellationToken)
        => InitializeAsync(installation, location, identity, runnerFactory: null, cancellationToken);

    internal static async Task<SharedMediaRepository> InitializeAsync(
        GitInstallationLocator installation,
        string location,
        GitIdentity? identity,
        Func<string, IGitCliRunner>? runnerFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(installation);
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        string normalizedLocation = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
        if (Directory.Exists(normalizedLocation))
        {
            SharedMediaRepository? existing = await OpenAsync(
                    installation,
                    normalizedLocation,
                    runnerFactory,
                    cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                existing.Dispose();
                throw new InvalidOperationException(
                    "The shared media folder is already inside a Git work tree.");
            }
        }

        var repository = new RepositoryInfo(normalizedLocation, normalizedLocation);
        GitCliVersionControlService service = CreateService(installation, repository, runnerFactory);
        try
        {
            await service.InitializeAsync(
                    new InitOptions(repository) { Identity = identity },
                    cancellationToken)
                .ConfigureAwait(false);
            RepositoryInfo bound = service.Repository ?? repository;
            return new SharedMediaRepository(service, normalizedLocation, bound.RepoRoot);
        }
        catch
        {
            service.Dispose();
            throw;
        }
    }

    public async Task<string?> GetRemoteAsync(CancellationToken cancellationToken)
    {
        string? remote = await GetRawRemoteAsync(cancellationToken).ConfigureAwait(false);
        return remote is null ? null : WithoutCredentials(remote);
    }

    public async Task<string?> GetRawRemoteAsync(CancellationToken cancellationToken)
    {
        // The service lists origin alone.
        IReadOnlyList<RemoteInfo> remotes = await _service.GetRemotesAsync(cancellationToken)
            .ConfigureAwait(false);
        return remotes.Count == 0 ? null : remotes[0].Url;
    }

    public Task<bool> HasConfiguredUpstreamAsync(CancellationToken cancellationToken)
        => _service.HasConfiguredUpstreamAsync(cancellationToken);

    // The URL another computer can clone: an http(s) URL loses the password or token it carries, and an SSH URL keeps the
    // user name it needs. A URL GitRemoteUrl refuses, such as one with a query, keeps nothing that looks like a secret.
    internal static string WithoutCredentials(string url)
    {
        try
        {
            return GitRemoteUrl.Parse(url).Url;
        }
        catch (ArgumentException)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                && uri.Scheme is "http" or "https"
                && !string.IsNullOrEmpty(uri.UserInfo))
            {
                url = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty }.Uri.AbsoluteUri;
            }

            return GitDiagnosticSanitizer.RedactCredentials(url);
        }
    }

    public async Task<SharedMediaCommit?> CommitFilesAsync(
        IReadOnlyCollection<string> files,
        string message,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        if (files.Count == 0)
        {
            return null;
        }

        if (!TryGetCanonicalPath(_repositoryRoot, out string canonicalRoot))
        {
            return null;
        }

        WorkspaceStatus status = await _service.GetStatusAsync(cancellationToken)
            .ConfigureAwait(false);
        var changedPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (FileChange change in status.Changes)
        {
            if (change.Status is not (FileChangeStatus.Added or FileChangeStatus.Modified))
            {
                continue;
            }

            string path = Path.Combine(
                canonicalRoot,
                change.Path.Replace('/', Path.DirectorySeparatorChar));
            if (TryGetCanonicalPath(path, out string canonicalPath))
            {
                changedPaths[canonicalPath] = change.Path;
            }
        }

        if (changedPaths.Count == 0 || !TryGetCanonicalPath(Location, out string canonicalLocation))
        {
            return null;
        }

        var selectedPaths = new List<string>();
        var selectedFiles = new List<string>();
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in files)
        {
            if (string.IsNullOrWhiteSpace(file) || !Path.IsPathFullyQualified(file))
            {
                continue;
            }

            string fullPath = Path.GetFullPath(file);
            if (!File.Exists(fullPath))
            {
                continue;
            }

            if (!TryGetCanonicalPath(fullPath, out string canonicalPath)
                || !FilePathComparison.IsSameOrDescendant(canonicalLocation, canonicalPath)
                || !changedPaths.TryGetValue(canonicalPath, out string? repositoryRelativePath)
                || !seenPaths.Add(repositoryRelativePath))
            {
                continue;
            }

            selectedPaths.Add(repositoryRelativePath);
            selectedFiles.Add(fullPath);
        }

        if (selectedPaths.Count == 0)
        {
            return null;
        }

        CommitResult result = await _service.CommitFilesAsync(
                selectedPaths,
                message,
                cancellationToken)
            .ConfigureAwait(false);
        return result is CommitResult.Committed committed
            ? new SharedMediaCommit(committed.Sha, selectedFiles)
            : null;
    }

    public Task<RemoteOpResult> PushAsync(IProgress<string>? progress, CancellationToken cancellationToken)
        => _service.PushAsync(progress, cancellationToken);

    public async Task<RemoteOpResult> PullAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        if (await GetRemoteAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            return new RemoteOpResult.Failed("The shared media folder has no origin remote.");
        }

        if (!await _service.HasConfiguredUpstreamAsync(cancellationToken).ConfigureAwait(false))
        {
            return new RemoteOpResult.Failed("The current branch has no upstream branch.");
        }

        return await ((IProjectVersionControlBackend)_service).ExecuteExclusiveAsync(
                async transaction =>
                {
                    CheckedOutBranchTip tip = await transaction.GetCheckedOutBranchTipAsync(
                            cancellationToken)
                        .ConfigureAwait(false);
                    PullPreflightResult preflight = await transaction.PreflightPullAsync(
                            tip,
                            cancellationToken,
                            progress)
                        .ConfigureAwait(false);
                    // A media folder keeps its own history; it never adopts a combined one.
                    if (preflight.Adoption is not null)
                    {
                        return new RemoteOpResult.Diverged(string.Empty);
                    }

                    if (preflight.Result is RemoteOpResult.Success
                        && preflight.UpstreamCommit is { } upstreamCommit)
                    {
                        await transaction.PrefetchCommitLfsObjectsAsync(
                                upstreamCommit,
                                LfsPrefetchScope.RepositoryWide,
                                cancellationToken,
                                progress)
                            .ConfigureAwait(false);
                        return await transaction.PullFastForwardAsync(
                                upstreamCommit,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    return preflight.Result;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task SetRemoteAsync(GitRemoteUrl remote, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(remote);
        string? expectedOrigin = await GetRawRemoteAsync(cancellationToken).ConfigureAwait(false);
        await SetRemoteAsync(remote, expectedOrigin, cancellationToken).ConfigureAwait(false);
    }

    internal Task SetRemoteAsync(
        GitRemoteUrl remote, string? expectedOrigin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(remote);
        return _service.SetRemoteAsync(remote, expectedOrigin, cancellationToken);
    }

    public Task<GitIdentity?> GetIdentityAsync(CancellationToken cancellationToken)
        => _service.GetIdentityAsync(cancellationToken);

    public Task SetLocalIdentityAsync(GitIdentity identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return _service.SetLocalIdentityAsync(identity, cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _service.Dispose();
    }

    private static GitCliVersionControlService CreateService(
        GitInstallationLocator installation,
        RepositoryInfo? repository,
        Func<string, IGitCliRunner>? runnerFactory)
    {
        return new GitCliVersionControlService(
            installation,
            repository,
            watcher: null,
            runnerFactory ?? (static gitPath => new GitCliRunner(gitPath)),
            isWorktreeMutationAllowed: static () => true);
    }

    private static bool TryGetCanonicalPath(string path, out string canonicalPath)
    {
        try
        {
            canonicalPath = Path.TrimEndingDirectorySeparator(
                FilePathComparison.ResolveCanonicalPath(path));
            return true;
        }
        catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException
                                       or ArgumentException
                                       or NotSupportedException)
        {
            canonicalPath = string.Empty;
            return false;
        }
    }
}
