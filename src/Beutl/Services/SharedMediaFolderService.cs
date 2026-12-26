using System.Collections.Specialized;
using Avalonia.Threading;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.Serialization;

namespace Beutl.Services;

internal sealed class SharedMediaFoldersChangedEventArgs(
    Beutl.Serialization.SharedMediaFolders previous,
    Beutl.Serialization.SharedMediaFolders current
) : EventArgs
{
    public Beutl.Serialization.SharedMediaFolders Previous { get; } = previous;

    public Beutl.Serialization.SharedMediaFolders Current { get; } = current;
}

internal sealed class SharedMediaFolderArrivedEventArgs(string name, string location) : EventArgs
{
    public string Name { get; } = name;

    public string Location { get; } = location;
}

// Keeps the shared media folders of the editor current with the setting, and lets the editor name and move folders on
// this computer.
internal sealed class SharedMediaFolderService : ISharedMediaFolderHost, IDisposable
{
    private readonly EditorConfig _editorConfig;
    private readonly GitInstallationLocator? _installation;
    private readonly GitRepositoryCloner? _cloner;
    private readonly string? _defaultRoot;
    private readonly object _refreshLock = new();
    private readonly object _creationIdsLock = new();
    private readonly object _downloadsLock = new();
    private readonly Dictionary<(string Owner, string Name), Guid> _creationIds = new();
    private readonly Dictionary<string, ActiveDownload> _downloads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _downloadFailures = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private CancellationTokenSource? _refreshCancellation;
    private volatile SharedMediaFolders _current = null!;
    private volatile bool _disposed;

    public SharedMediaFolderService(EditorConfig editorConfig)
        : this(editorConfig, installation: null, defaultRoot: null) { }

    public SharedMediaFolderService(EditorConfig editorConfig, GitInstallationLocator installation)
        : this(editorConfig, installation ?? throw new ArgumentNullException(nameof(installation)), defaultRoot: null)
    { }

    internal SharedMediaFolderService(
        EditorConfig editorConfig,
        GitInstallationLocator? installation,
        string? defaultRoot
    )
    {
        ArgumentNullException.ThrowIfNull(editorConfig);
        _editorConfig = editorConfig;
        _installation = installation;
        _cloner = installation is null ? null : new GitRepositoryCloner(installation);
        _defaultRoot = defaultRoot;
        _current = CreateFolders();
        editorConfig.SharedMediaFolders.CollectionChanged += OnFoldersChanged;
        if (_installation is not null)
        {
            _ = RefreshRemotesAsync(CancellationToken.None);
        }
    }

    public Beutl.Serialization.SharedMediaFolders Current => _current;

    public event EventHandler<SharedMediaFoldersChangedEventArgs>? Changed;

    public event EventHandler<SharedMediaFolderArrivedEventArgs>? FolderArrived;

    public event EventHandler? DownloadsChanged;

    // Test seam: replaces creating the hosted repository and connecting its remote.
    internal Func<
        string,
        BeutlApiApplication,
        AuthenticatedUser,
        SharedMediaRepository,
        CancellationToken,
        Task
    >? ConnectHostedRemoteForTesting { get; set; }

    // Test seam: replaces validating and reconnecting an existing hosted repository when a publish is retried.
    internal Func<
        string,
        string,
        BeutlApiApplication,
        AuthenticatedUser,
        SharedMediaRepository,
        CancellationToken,
        Task
    >? ReconnectHostedRemoteForTesting { get; set; }

    // Test seam: replaces the Git runner of the cloner, so tests can hold a download or observe the clone command.
    internal Func<string, IGitCliRunner>? CloneRunnerForTesting { get; set; }

    public string Add(string folderPath) => SharedMediaFolderNaming.Add(_editorConfig.SharedMediaFolders, folderPath);

    public void SetLocation(string name, string folderPath) =>
        SharedMediaFolderNaming.SetLocation(_editorConfig.SharedMediaFolders, name, folderPath);

    public void Remove(string name)
    {
        _editorConfig.SharedMediaFolders.Remove(name);
    }

    public IReadOnlyCollection<SharedMediaDownload> Downloads
    {
        get
        {
            lock (_downloadsLock)
            {
                return _downloads.Values.Select(static active => active.Download).ToArray();
            }
        }
    }

    public SharedMediaDownload? FindDownload(string name)
    {
        lock (_downloadsLock)
        {
            return _downloads.TryGetValue(name, out ActiveDownload? active) ? active.Download : null;
        }
    }

    public string? GetLastDownloadFailure(string name)
    {
        lock (_downloadsLock)
        {
            return _downloadFailures.TryGetValue(name, out string? reason) ? reason : null;
        }
    }

    public Task<SharedMediaCloneResult> CloneAsync(
        string name,
        string remote,
        BeutlApiApplication? api,
        CancellationToken cancellationToken
    ) => CloneAsync(name, remote, Current.GetLocation(name), api, cancellationToken);

    public async Task<SharedMediaCloneResult> CloneAsync(
        string name,
        string remote,
        string destination,
        BeutlApiApplication? api,
        CancellationToken cancellationToken
    ) =>
        await CloneInternalAsync(name, remote, destination, api, cloneOverride: null, cancellationToken)
            .ConfigureAwait(false);

    // Test seam: replaces the clone itself while keeping the download tracking, registration and arrival.
    internal Task<SharedMediaCloneResult> CloneWithOverrideAsync(
        string name,
        string remote,
        string destination,
        BeutlApiApplication? api,
        Func<
            string,
            string,
            string,
            IProgress<string>,
            BeutlApiApplication?,
            CancellationToken,
            Task<SharedMediaCloneResult>
        > cloneOverride,
        CancellationToken cancellationToken
    ) => CloneInternalAsync(name, remote, destination, api, cloneOverride, cancellationToken);

    private async Task<SharedMediaCloneResult> CloneInternalAsync(
        string name,
        string remote,
        string destination,
        BeutlApiApplication? api,
        Func<
            string,
            string,
            string,
            IProgress<string>,
            BeutlApiApplication?,
            CancellationToken,
            Task<SharedMediaCloneResult>
        >? cloneOverride,
        CancellationToken cancellationToken
    )
    {
        destination = SharedMediaFolderNaming.Normalize(destination);
        ActiveDownload active;
        bool started = false;
        lock (_downloadsLock)
        {
            if (!_downloads.TryGetValue(name, out active!))
            {
                active = new ActiveDownload(
                    new SharedMediaDownload(name, destination),
                    new TaskCompletionSource<SharedMediaCloneResult>(TaskCreationOptions.RunContinuationsAsynchronously)
                );
                _downloads.Add(name, active);
                _downloadFailures.Remove(name);
                started = true;
            }
        }

        if (started)
        {
            DownloadsChanged?.Invoke(this, EventArgs.Empty);
            _ = RunDownloadAsync(name, remote, destination, api, cloneOverride, active);
        }

        return await active.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<string> GetDownloadDestinations(string name)
    {
        var destinations = new List<string>();
        var seen = new HashSet<string>(StringComparer.FromComparison(PathBoundary.Comparison));
        void Add(string path)
        {
            string normalized = SharedMediaFolderNaming.Normalize(path);
            if (seen.Add(normalized))
                destinations.Add(normalized);
        }

        if (_editorConfig.SharedMediaFolders.TryGetValue(name, out string? registered))
            Add(registered);
        Add(Path.Combine(Current.DefaultRoot, name));
        int extraParents = 0;
        foreach ((string otherName, string location) in _editorConfig.SharedMediaFolders)
        {
            if (extraParents >= 2)
                break;
            if (string.Equals(otherName, name, StringComparison.Ordinal))
                continue;
            string? parent = Path.GetDirectoryName(SharedMediaFolderNaming.Normalize(location));
            if (parent is null || !Directory.Exists(parent))
                continue;
            string candidate = SharedMediaFolderNaming.Normalize(Path.Combine(parent, name));
            if (seen.Add(candidate))
            {
                destinations.Add(candidate);
                extraParents++;
            }
        }

        return destinations;
    }

    public async Task<string> ResolvePickedDestinationAsync(
        string name,
        string remote,
        string pickedFolder,
        CancellationToken cancellationToken
    )
    {
        string picked = SharedMediaFolderNaming.Normalize(pickedFolder);
        // A folder Git cannot examine is not this repository; the download then reports why it cannot proceed.
        if (await IsSameRepositoryTopAsync(picked, remote, cancellationToken).ConfigureAwait(false))
            return picked;

        if (
            Directory.Exists(picked)
            && !IsDestinationOccupied(picked)
            && string.Equals(Path.GetFileName(picked), name, PathBoundary.Comparison)
        )
        {
            return picked;
        }

        return SharedMediaFolderNaming.Normalize(Path.Combine(picked, name));
    }

    private async Task RunDownloadAsync(
        string name,
        string remote,
        string destination,
        BeutlApiApplication? api,
        Func<
            string,
            string,
            string,
            IProgress<string>,
            BeutlApiApplication?,
            CancellationToken,
            Task<SharedMediaCloneResult>
        >? cloneOverride,
        ActiveDownload active
    )
    {
        SharedMediaDownload download = active.Download;
        CancellationToken token = download.Token;
        SharedMediaCloneResult result;
        try
        {
            result = await DownloadCoreAsync(name, remote, destination, api, download, cloneOverride, token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            result = new SharedMediaCloneResult.Canceled();
        }
        catch (Exception ex)
        {
            string reason = ex is GitOperationException { Stderr.Length: 0 }
                ? Strings.HostedGit_CloneFailed
                : ex.Message;
            SetDownloadFailure(name, reason);
            result = new SharedMediaCloneResult.Failed(reason);
        }
        finally
        {
            lock (_downloadsLock)
            {
                if (_downloads.TryGetValue(name, out ActiveDownload? current) && ReferenceEquals(current, active))
                {
                    _downloads.Remove(name);
                }
            }
        }

        download.DisposeCancellation();
        DownloadsChanged?.Invoke(this, EventArgs.Empty);
        active.Completion.TrySetResult(result);
    }

    private async Task<SharedMediaCloneResult> DownloadCoreAsync(
        string name,
        string remote,
        string destination,
        BeutlApiApplication? api,
        SharedMediaDownload download,
        Func<
            string,
            string,
            string,
            IProgress<string>,
            BeutlApiApplication?,
            CancellationToken,
            Task<SharedMediaCloneResult>
        >? cloneOverride,
        CancellationToken token
    )
    {
        if (await IsSameRepositoryTopAsync(destination, remote, token).ConfigureAwait(false))
        {
            await RegisterAndRaiseAsync(name, destination).ConfigureAwait(false);
            ClearDownloadFailure(name);
            return new SharedMediaCloneResult.FoundExisting(destination);
        }

        if (IsDestinationOccupied(destination))
        {
            string reason = string.Format(Strings.SharedMediaFolder_DestinationNotEmpty, destination);
            SetDownloadFailure(name, reason);
            return new SharedMediaCloneResult.Failed(reason);
        }

        if (cloneOverride is not null)
        {
            try
            {
                var overrideProgress = new DownloadProgress(download);
                SharedMediaCloneResult overrideResult = await cloneOverride(
                        name,
                        remote,
                        destination,
                        overrideProgress,
                        api,
                        token
                    )
                    .ConfigureAwait(false);
                switch (overrideResult)
                {
                    case SharedMediaCloneResult.Cloned cloned:
                        string clonedLocation = SharedMediaFolderNaming.Normalize(cloned.Location);
                        await RegisterAndRaiseAsync(name, clonedLocation).ConfigureAwait(false);
                        ClearDownloadFailure(name);
                        return new SharedMediaCloneResult.Cloned(clonedLocation);
                    case SharedMediaCloneResult.FoundExisting found:
                        string foundLocation = SharedMediaFolderNaming.Normalize(found.Location);
                        await RegisterAndRaiseAsync(name, foundLocation).ConfigureAwait(false);
                        ClearDownloadFailure(name);
                        return new SharedMediaCloneResult.FoundExisting(foundLocation);
                    case SharedMediaCloneResult.Failed failed:
                        SetDownloadFailure(name, failed.Reason);
                        return failed;
                    default:
                        return overrideResult;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new SharedMediaCloneResult.Canceled();
            }
            catch (Exception ex)
            {
                string reason = ex is GitOperationException { Stderr.Length: 0 }
                    ? Strings.HostedGit_CloneFailed
                    : ex.Message;
                SetDownloadFailure(name, reason);
                return new SharedMediaCloneResult.Failed(reason);
            }
        }

        if (_cloner is null)
        {
            string reason = Strings.VersionControl_GitNotInstalled;
            SetDownloadFailure(name, reason);
            return new SharedMediaCloneResult.Failed(reason);
        }

        GitRepositoryCloner cloner = CloneRunnerForTesting is { } runnerFactory
            ? new GitRepositoryCloner(_installation!, runnerFactory)
            : _cloner;
        try
        {
            var progress = new DownloadProgress(download);
            if (HostedGitRemoteUrl.TryGetRepositoryId(remote, out Guid id))
            {
                if (api?.AuthenticatedUser.Value is not { } owner)
                    return new SharedMediaCloneResult.SignInRequired();

                HostedGitRepositoryService service = api.GetResource<HostedGitRepositoryService>();
                GitRepositorySummary repository = await service.GetAsync(id, token, owner).ConfigureAwait(false);
                await HostedGitRepositoryConnection
                    .ConfigureAsync(
                        service,
                        owner,
                        repository,
                        (hostedRemote, ct) =>
                            cloner.CloneAsync(hostedRemote, destination, revision: null, progress, ct),
                        token
                    )
                    .ConfigureAwait(false);
            }
            else
            {
                await cloner
                    .CloneAsync(remote, destination, progress: progress, cancellationToken: token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new SharedMediaCloneResult.Canceled();
        }
        catch (Exception ex)
        {
            string reason = ex is GitOperationException { Stderr.Length: 0 }
                ? Strings.HostedGit_CloneFailed
                : ex.Message;
            SetDownloadFailure(name, reason);
            return new SharedMediaCloneResult.Failed(reason);
        }

        await RegisterAndRaiseAsync(name, destination).ConfigureAwait(false);
        ClearDownloadFailure(name);
        return new SharedMediaCloneResult.Cloned(destination);
    }

    private async Task<bool> IsSameRepositoryTopAsync(
        string destination,
        string remote,
        CancellationToken cancellationToken
    )
    {
        if (_installation is null)
            return false;
        try
        {
            using SharedMediaRepository? repository = await SharedMediaRepository
                .OpenAsync(_installation, destination, cancellationToken)
                .ConfigureAwait(false);
            if (repository is not { IsRepositoryTop: true })
                return false;
            string? origin = await repository.GetRemoteAsync(cancellationToken).ConfigureAwait(false);
            return IsSameRemote(origin, remote);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsSameRemote(string? origin, string? remote)
    {
        if (string.IsNullOrWhiteSpace(origin) || string.IsNullOrWhiteSpace(remote))
            return false;
        bool originHosted = HostedGitRemoteUrl.TryGetRepositoryId(origin, out Guid originId);
        bool remoteHosted = HostedGitRemoteUrl.TryGetRepositoryId(remote, out Guid remoteId);
        if (originHosted && remoteHosted)
            return originId == remoteId;
        try
        {
            return string.Equals(
                GitRemoteUrl.Parse(origin).Url,
                GitRemoteUrl.Parse(remote).Url,
                StringComparison.Ordinal
            );
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool IsDestinationOccupied(string destination)
    {
        try
        {
            return File.Exists(destination)
                || (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private async Task RegisterAndRaiseAsync(string name, string destination)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            SharedMediaFolderNaming.SetLocation(_editorConfig.SharedMediaFolders, name, destination);
        }
        else
        {
            await Dispatcher.UIThread.InvokeAsync(
                () => SharedMediaFolderNaming.SetLocation(_editorConfig.SharedMediaFolders, name, destination),
                DispatcherPriority.Normal
            );
        }

        await RefreshRemotesAsync(CancellationToken.None).ConfigureAwait(false);
        FolderArrived?.Invoke(this, new SharedMediaFolderArrivedEventArgs(name, destination));
    }

    private void SetDownloadFailure(string name, string reason)
    {
        lock (_downloadsLock)
        {
            _downloadFailures[name] = reason;
        }
    }

    private void ClearDownloadFailure(string name)
    {
        lock (_downloadsLock)
        {
            _downloadFailures.Remove(name);
        }
    }

    private sealed class ActiveDownload(
        SharedMediaDownload download,
        TaskCompletionSource<SharedMediaCloneResult> completion
    )
    {
        public SharedMediaDownload Download { get; } = download;

        public TaskCompletionSource<SharedMediaCloneResult> Completion { get; } = completion;
    }

    private sealed class DownloadProgress(SharedMediaDownload download) : IProgress<string>
    {
        public void Report(string value) => download.Report(value);
    }

    public async Task<SharedMediaPublishResult> PublishAsync(
        string name,
        BeutlApiApplication? api,
        Func<CancellationToken, Task<GitIdentity?>>? requestIdentity,
        IProgress<string>? progress,
        CancellationToken ct
    )
    {
        SharedMediaRepository? media = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            string location = Current.GetLocation(name);
            if (!Directory.Exists(location))
                return new SharedMediaPublishResult.Failed(SettingsStrings.SharedMediaFolder_NotOnThisComputer);

            if (api is null || api.AuthenticatedUser.Value is not { } owner)
                return new SharedMediaPublishResult.SignInRequired();

            // Before the folder becomes a repository: a name Beutl Hosted Git refuses would leave it half published.
            if (!HostedGitRepositoryService.IsValidRepositoryName(name))
                return new SharedMediaPublishResult.Failed(Strings.HostedGit_InvalidRepositoryName);

            if (_installation is null)
                return new SharedMediaPublishResult.Failed(Strings.VersionControl_GitNotInstalled);

            media = await SharedMediaRepository.OpenAsync(_installation, location, ct).ConfigureAwait(false);
            bool alreadyLinkedToHostedRemote = false;
            if (media is not null)
            {
                if (!media.IsRepositoryTop)
                    return new SharedMediaPublishResult.InsideAnotherRepository();

                string? rawRemote = await media.GetRawRemoteAsync(ct).ConfigureAwait(false);
                string? existingRemote = rawRemote is null ? null : SharedMediaRepository.WithoutCredentials(rawRemote);
                if (!string.IsNullOrEmpty(existingRemote))
                {
                    if (
                        !HostedGitRemoteUrl.TryGetRepositoryId(existingRemote, out _)
                        || await media.HasConfiguredUpstreamAsync(ct).ConfigureAwait(false)
                    )
                    {
                        return new SharedMediaPublishResult.AlreadyHasRemote(existingRemote);
                    }

                    // The first push to this hosted repository did not finish, so the origin it kept is pushed
                    // again rather than creating another repository or reporting AlreadyHasRemote.
                    Func<
                        string,
                        string,
                        BeutlApiApplication,
                        AuthenticatedUser,
                        SharedMediaRepository,
                        CancellationToken,
                        Task
                    > reconnect = ReconnectHostedRemoteForTesting ?? ReconnectHostedRemoteAsync;
                    await reconnect(existingRemote, rawRemote ?? existingRemote, api, owner, media, ct)
                        .ConfigureAwait(false);
                    alreadyLinkedToHostedRemote = true;
                }
            }
            else
            {
                try
                {
                    media = await SharedMediaRepository
                        .InitializeAsync(_installation, location, identity: null, ct)
                        .ConfigureAwait(false);
                }
                catch (GitIdentityRequiredException ex)
                {
                    GitIdentity? identity = requestIdentity is null
                        ? null
                        : await RequestIdentityOnUiThreadAsync(requestIdentity, ct).ConfigureAwait(false);
                    if (identity is null)
                        return new SharedMediaPublishResult.Failed(ex.Message);

                    media = await SharedMediaRepository
                        .InitializeAsync(_installation, location, identity, ct)
                        .ConfigureAwait(false);
                }
            }

            if (!alreadyLinkedToHostedRemote)
            {
                Func<
                    string,
                    BeutlApiApplication,
                    AuthenticatedUser,
                    SharedMediaRepository,
                    CancellationToken,
                    Task
                > connect = ConnectHostedRemoteForTesting ?? ConnectHostedRemoteAsync;
                await connect(name, api, owner, media, ct).ConfigureAwait(false);
            }

            RemoteOpResult push = await media.PushAsync(progress, ct).ConfigureAwait(false);
            if (push is not RemoteOpResult.Success)
            {
                // Connecting wrote the hosted origin; refresh even when the push fails so Settings can show that
                // this folder still has an unfinished upload instead of leaving its old publish state.
                try
                {
                    await RefreshRemotesAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Keep the original push failure if refreshing the folder state also fails.
                }

                return new SharedMediaPublishResult.Failed(VersionControlTabViewModel.GetRemoteResultMessage(push));
            }

            await RefreshRemotesAsync(ct).ConfigureAwait(false);
            if (!await media.HasConfiguredUpstreamAsync(ct).ConfigureAwait(false))
            {
                // The push transferred the files, but the upstream could not be recorded, so the folder is not
                // publishable yet. Report a recoverable failure so Settings keeps Finish publishing visible.
                return new SharedMediaPublishResult.Failed(SettingsStrings.SharedMediaFolder_PublishUpstreamMissing);
            }

            string? remote = Current.GetRemote(name);
            if (string.IsNullOrEmpty(remote))
                remote = await media.GetRemoteAsync(ct).ConfigureAwait(false);
            return new SharedMediaPublishResult.Published(remote ?? string.Empty);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new SharedMediaPublishResult.Failed(ex.Message);
        }
        finally
        {
            media?.Dispose();
        }
    }

    // The identity prompt is a flyout, which has to be made on the UI thread, while this runs on Git's continuations.
    private static Task<GitIdentity?> RequestIdentityOnUiThreadAsync(
        Func<CancellationToken, Task<GitIdentity?>> requestIdentity,
        CancellationToken cancellationToken
    ) =>
        Dispatcher.UIThread.CheckAccess()
            ? requestIdentity(cancellationToken)
            : Dispatcher.UIThread.InvokeAsync(() => requestIdentity(cancellationToken), DispatcherPriority.Normal);

    private async Task ConnectHostedRemoteAsync(
        string name,
        BeutlApiApplication api,
        AuthenticatedUser owner,
        SharedMediaRepository media,
        CancellationToken cancellationToken
    )
    {
        HostedGitRepositoryService service = api.GetResource<HostedGitRepositoryService>();
        (string Owner, string Name) key = (owner.Profile.Id, name.Trim());
        Guid creationId;
        lock (_creationIdsLock)
        {
            if (!_creationIds.TryGetValue(key, out creationId))
            {
                creationId = Guid.NewGuid();
                _creationIds.Add(key, creationId);
            }
        }

        // A folder that holds a Beutl project stays a project on Beutl Hosted Git, so the project lists keep showing it,
        // as they do for such a folder that was uploaded before repositories had a kind.
        string kind =
            GitRepositoryCloner.FindProjectFiles(Current.GetLocation(name), cancellationToken).Count == 0
                ? GitRepositoryKinds.Media
                : GitRepositoryKinds.Project;
        GitRepositorySummary repository = await service
            .CreateAsync(name, kind, creationId, owner, cancellationToken)
            .ConfigureAwait(false);
        await HostedGitRepositoryConnection
            .ConfigureAsync(
                service,
                owner,
                repository,
                (remote, token) => media.SetRemoteAsync(remote, token),
                cancellationToken
            )
            .ConfigureAwait(false);
        lock (_creationIdsLock)
        {
            if (_creationIds.TryGetValue(key, out Guid current) && current == creationId)
                _creationIds.Remove(key);
        }
    }

    // Reuses the signed-in owner's hosted repository when a first push is retried: verifies the repository and its
    // configured origin, obtains a fresh desktop token under this owner, and checks that every push destination
    // stays on that same hosted repository before pushing.
    private async Task ReconnectHostedRemoteAsync(
        string remote,
        string rawOrigin,
        BeutlApiApplication api,
        AuthenticatedUser owner,
        SharedMediaRepository media,
        CancellationToken cancellationToken
    )
    {
        if (!HostedGitRemoteUrl.TryGetRepositoryId(remote, out Guid id))
            throw new InvalidOperationException(Strings.HostedGit_InvalidRepositoryUrl);

        HostedGitRepositoryService service = api.GetResource<HostedGitRepositoryService>();
        GitRepositorySummary repository = await service.GetAsync(id, cancellationToken, owner).ConfigureAwait(false);
        if (!HostedGitRemoteUrl.TryParseAdvertised(remote, repository, out _))
            throw new InvalidOperationException(Strings.HostedGit_PushDestinationMismatch);

        await HostedGitRepositoryConnection
            .ConfigureAsync(
                service,
                owner,
                repository,
                (hostedRemote, token) => media.SetRemoteAsync(hostedRemote, rawOrigin, token),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    // Starts a remote refresh, canceling one still going, and awaits the new run. Later stages call it after a clone
    // or a publish.
    public Task RefreshRemotesAsync(CancellationToken cancellationToken = default)
    {
        if (_installation is null)
        {
            return Task.CompletedTask;
        }

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_refreshLock)
        {
            if (_disposed)
            {
                cancellation.Dispose();
                return Task.CompletedTask;
            }

            _refreshCancellation?.Cancel();
            _refreshCancellation = cancellation;
        }

        return Task.Run(() => RefreshRemotesCoreAsync(cancellation, cancellationToken), CancellationToken.None);
    }

    public void Dispose()
    {
        lock (_refreshLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            CancellationTokenSource? cancellation = _refreshCancellation;
            _refreshCancellation = null;
            cancellation?.Cancel();
        }

        _editorConfig.SharedMediaFolders.CollectionChanged -= OnFoldersChanged;
    }

    private void OnFoldersChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed)
            return;
        Beutl.Serialization.SharedMediaFolders previous = _current;
        Beutl.Serialization.SharedMediaFolders current = CreateFolders();
        _current = current;
        Changed?.Invoke(this, new SharedMediaFoldersChangedEventArgs(previous, current));
        if (_installation is not null)
        {
            _ = RefreshRemotesAsync(CancellationToken.None);
        }
    }

    private SharedMediaFolders CreateFolders() =>
        _defaultRoot is null
            ? _editorConfig.CreateSharedMediaFolders()
            : new SharedMediaFolders(_editorConfig.SharedMediaFolders, _defaultRoot);

    private async Task RefreshRemotesCoreAsync(
        CancellationTokenSource cancellation,
        CancellationToken cancellationToken
    )
    {
        CancellationToken token = cancellation.Token;
        try
        {
            await _runGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await RefreshRemotesOnceAsync(token).ConfigureAwait(false);
            }
            finally
            {
                _runGate.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
        }
        finally
        {
            lock (_refreshLock)
            {
                if (ReferenceEquals(_refreshCancellation, cancellation))
                {
                    _refreshCancellation = null;
                }

                cancellation.Dispose();
            }
        }
    }

    private async Task RefreshRemotesOnceAsync(CancellationToken cancellationToken)
    {
        SharedMediaFolders folders = _current;
        var targets = new List<(string Name, string Location)>();
        foreach ((string name, string location) in folders.Locations)
        {
            targets.Add((name, location));
        }

        try
        {
            if (Directory.Exists(folders.DefaultRoot))
            {
                foreach (string directory in Directory.EnumerateDirectories(folders.DefaultRoot))
                {
                    string name = Path.GetFileName(directory);
                    if (SharedMediaFolders.IsValidName(name) && !folders.Locations.ContainsKey(name))
                    {
                        targets.Add((name, directory));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A default root that cannot be read has no folders to scan.
        }

        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        var unpublishedHostedFolders = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string name, string location) in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using SharedMediaRepository? repository = await SharedMediaRepository
                    .OpenAsync(_installation!, location, cancellationToken)
                    .ConfigureAwait(false);
                if (repository is null || !repository.IsRepositoryTop)
                {
                    continue;
                }

                string? remote = await repository.GetRemoteAsync(cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(remote))
                {
                    bool unpublished = false;
                    if (HostedGitRemoteUrl.TryGetRepositoryId(remote, out _))
                    {
                        try
                        {
                            unpublished = !await repository
                                .HasConfiguredUpstreamAsync(cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception)
                        {
                            // An upstream that cannot be read keeps the remote and leaves the folder as published.
                            unpublished = false;
                        }
                    }

                    found[name] = remote;
                    if (unpublished)
                    {
                        unpublishedHostedFolders.Add(name);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // A folder that cannot be examined has no remote; the others still count.
                continue;
            }
        }

        SharedMediaFolders? changedFrom = null;
        SharedMediaFolders? changedTo = null;
        lock (_refreshLock)
        {
            if (_disposed || !ReferenceEquals(_current, folders))
            {
                return;
            }

            if (
                !RemotesDiffer(folders.Remotes, found)
                && folders.UnpublishedHostedFolders.SetEquals(unpublishedHostedFolders)
            )
            {
                return;
            }

            changedFrom = folders;
            changedTo = folders.WithRemotes(found, unpublishedHostedFolders);
            _current = changedTo;
        }

        if (changedFrom is not null && changedTo is not null)
        {
            Changed?.Invoke(this, new SharedMediaFoldersChangedEventArgs(changedFrom, changedTo));
        }
    }

    private static bool RemotesDiffer(
        IReadOnlyDictionary<string, string> previous,
        IReadOnlyDictionary<string, string> current
    )
    {
        if (previous.Count != current.Count)
        {
            return true;
        }

        foreach (KeyValuePair<string, string> pair in previous)
        {
            if (
                !current.TryGetValue(pair.Key, out string? remote)
                || !string.Equals(pair.Value, remote, StringComparison.Ordinal)
            )
            {
                return true;
            }
        }

        return false;
    }
}
