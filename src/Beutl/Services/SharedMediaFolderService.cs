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
    Beutl.Serialization.SharedMediaFolders current) : EventArgs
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
    private readonly Dictionary<(string Owner, string Name), Guid> _creationIds = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private CancellationTokenSource? _refreshCancellation;
    private volatile SharedMediaFolders _current = null!;
    private volatile bool _disposed;

    public SharedMediaFolderService(EditorConfig editorConfig)
        : this(editorConfig, installation: null, defaultRoot: null)
    {
    }

    public SharedMediaFolderService(EditorConfig editorConfig, GitInstallationLocator installation)
        : this(editorConfig, installation ?? throw new ArgumentNullException(nameof(installation)), defaultRoot: null)
    {
    }

    internal SharedMediaFolderService(
        EditorConfig editorConfig,
        GitInstallationLocator? installation,
        string? defaultRoot)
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

    // Test seam: replaces creating the hosted repository and connecting its remote.
    internal Func<string, BeutlApiApplication, AuthenticatedUser, SharedMediaRepository, CancellationToken, Task>?
        ConnectHostedRemoteForTesting
    { get; set; }

    public string Add(string folderPath)
        => SharedMediaFolderNaming.Add(_editorConfig.SharedMediaFolders, folderPath);

    public void SetLocation(string name, string folderPath)
        => SharedMediaFolderNaming.SetLocation(_editorConfig.SharedMediaFolders, name, folderPath);

    public void Remove(string name)
    {
        _editorConfig.SharedMediaFolders.Remove(name);
    }

    public async Task<SharedMediaCloneResult> CloneAsync(
        string name, string remote, BeutlApiApplication? api, CancellationToken cancellationToken)
    {
        if (_cloner is null)
            return new SharedMediaCloneResult.Failed(Strings.VersionControl_GitNotInstalled);

        string destination = Current.GetLocation(name);
        try
        {
            if (HostedGitRemoteUrl.TryGetRepositoryId(remote, out Guid id))
            {
                if (api?.AuthenticatedUser.Value is not { } owner)
                    return new SharedMediaCloneResult.SignInRequired();

                HostedGitRepositoryService service = api.GetResource<HostedGitRepositoryService>();
                GitRepositorySummary repository = await service.GetAsync(id, cancellationToken, owner)
                    .ConfigureAwait(false);
                await HostedGitRepositoryConnection.ConfigureAsync(service, owner, repository,
                    (hostedRemote, token) => _cloner.CloneAsync(
                        hostedRemote, destination, revision: null, progress: null, token),
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _cloner.CloneAsync(remote, destination, progress: null,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            string reason = ex is GitOperationException { Stderr.Length: 0 }
                ? Strings.HostedGit_CloneFailed : ex.Message;
            return new SharedMediaCloneResult.Failed(reason);
        }

        await RefreshRemotesAsync(cancellationToken).ConfigureAwait(false);
        FolderArrived?.Invoke(this, new SharedMediaFolderArrivedEventArgs(name, destination));
        return new SharedMediaCloneResult.Cloned(destination);
    }

    public async Task<SharedMediaPublishResult> PublishAsync(
        string name,
        BeutlApiApplication? api,
        Func<CancellationToken, Task<GitIdentity?>>? requestIdentity,
        IProgress<string>? progress,
        CancellationToken ct)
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
            if (media is not null)
            {
                if (!media.IsRepositoryTop)
                    return new SharedMediaPublishResult.InsideAnotherRepository();

                string? existingRemote = await media.GetRemoteAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(existingRemote))
                    return new SharedMediaPublishResult.AlreadyHasRemote(existingRemote);
            }
            else
            {
                try
                {
                    media = await SharedMediaRepository.InitializeAsync(
                            _installation,
                            location,
                            identity: null,
                            ct)
                        .ConfigureAwait(false);
                }
                catch (GitIdentityRequiredException ex)
                {
                    GitIdentity? identity = requestIdentity is null
                        ? null
                        : await RequestIdentityOnUiThreadAsync(requestIdentity, ct).ConfigureAwait(false);
                    if (identity is null)
                        return new SharedMediaPublishResult.Failed(ex.Message);

                    media = await SharedMediaRepository.InitializeAsync(_installation, location, identity, ct)
                        .ConfigureAwait(false);
                }
            }

            Func<string, BeutlApiApplication, AuthenticatedUser, SharedMediaRepository, CancellationToken, Task> connect =
                ConnectHostedRemoteForTesting ?? ConnectHostedRemoteAsync;
            await connect(name, api, owner, media, ct).ConfigureAwait(false);

            RemoteOpResult push = await media.PushAsync(progress, ct).ConfigureAwait(false);
            if (push is not RemoteOpResult.Success)
            {
                return new SharedMediaPublishResult.Failed(
                    VersionControlTabViewModel.GetRemoteResultMessage(push));
            }

            await RefreshRemotesAsync(ct).ConfigureAwait(false);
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
        Func<CancellationToken, Task<GitIdentity?>> requestIdentity, CancellationToken cancellationToken)
        => Dispatcher.UIThread.CheckAccess()
            ? requestIdentity(cancellationToken)
            : Dispatcher.UIThread.InvokeAsync(() => requestIdentity(cancellationToken), DispatcherPriority.Normal);

    private async Task ConnectHostedRemoteAsync(
        string name,
        BeutlApiApplication api,
        AuthenticatedUser owner,
        SharedMediaRepository media,
        CancellationToken cancellationToken)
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
        string kind = GitRepositoryCloner.FindProjectFiles(Current.GetLocation(name), cancellationToken).Count == 0
            ? GitRepositoryKinds.Media
            : GitRepositoryKinds.Project;
        GitRepositorySummary repository = await service.CreateAsync(
                name, kind, creationId, owner, cancellationToken)
            .ConfigureAwait(false);
        await HostedGitRepositoryConnection.ConfigureAsync(
                service,
                owner,
                repository,
                (remote, token) => media.SetRemoteAsync(remote, token),
                cancellationToken)
            .ConfigureAwait(false);
        lock (_creationIdsLock)
        {
            if (_creationIds.TryGetValue(key, out Guid current) && current == creationId)
                _creationIds.Remove(key);
        }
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
            if (_disposed) return;
            _disposed = true;
            CancellationTokenSource? cancellation = _refreshCancellation;
            _refreshCancellation = null;
            cancellation?.Cancel();
        }

        _editorConfig.SharedMediaFolders.CollectionChanged -= OnFoldersChanged;
    }

    private void OnFoldersChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed) return;
        Beutl.Serialization.SharedMediaFolders previous = _current;
        Beutl.Serialization.SharedMediaFolders current = CreateFolders();
        _current = current;
        Changed?.Invoke(this, new SharedMediaFoldersChangedEventArgs(previous, current));
        if (_installation is not null)
        {
            _ = RefreshRemotesAsync(CancellationToken.None);
        }
    }

    private SharedMediaFolders CreateFolders()
        => _defaultRoot is null
            ? _editorConfig.CreateSharedMediaFolders()
            : new SharedMediaFolders(_editorConfig.SharedMediaFolders, _defaultRoot);

    private async Task RefreshRemotesCoreAsync(
        CancellationTokenSource cancellation,
        CancellationToken cancellationToken)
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
        foreach ((string name, string location) in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using SharedMediaRepository? repository = await SharedMediaRepository.OpenAsync(
                        _installation!,
                        location,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (repository is null || !repository.IsRepositoryTop)
                {
                    continue;
                }

                string? remote = await repository.GetRemoteAsync(cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(remote))
                {
                    found[name] = remote;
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

            if (!RemotesDiffer(folders.Remotes, found))
            {
                return;
            }

            changedFrom = folders;
            changedTo = folders.WithRemotes(found);
            _current = changedTo;
        }

        if (changedFrom is not null && changedTo is not null)
        {
            Changed?.Invoke(this, new SharedMediaFoldersChangedEventArgs(changedFrom, changedTo));
        }
    }

    private static bool RemotesDiffer(
        IReadOnlyDictionary<string, string> previous,
        IReadOnlyDictionary<string, string> current)
    {
        if (previous.Count != current.Count)
        {
            return true;
        }

        foreach (KeyValuePair<string, string> pair in previous)
        {
            if (!current.TryGetValue(pair.Key, out string? remote)
                || !string.Equals(pair.Value, remote, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
