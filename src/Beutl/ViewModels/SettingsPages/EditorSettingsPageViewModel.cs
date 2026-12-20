using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia.Threading;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.Serialization;
using Beutl.Services;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed class SharedMediaFolderRowViewModel(string name, string location, string? remote = null)
{
    public string Name { get; } = name;

    public string Location { get; } = location;

    public bool IsMissing { get; } = !Directory.Exists(location);

    public string? Remote { get; } = string.IsNullOrEmpty(remote) ? null : remote;

    public bool HasRemote => Remote is not null;

    public string? RepositoryText { get; } = string.IsNullOrEmpty(remote)
        ? null
        : string.Format(SettingsStrings.SharedMediaFolder_Repository, remote);

    public bool CanPublish => !IsMissing && !HasRemote;
}

public abstract record HostedMediaFolderListResult
{
    private HostedMediaFolderListResult()
    {
    }

    public sealed record SignedOut : HostedMediaFolderListResult;

    public sealed record Failed(string Message) : HostedMediaFolderListResult;

    public sealed record Loaded(IReadOnlyList<GitRepositorySummary> Candidates) : HostedMediaFolderListResult;
}

public sealed class EditorSettingsPageViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly EditorConfig _config;
    private readonly SharedMediaFolderService? _sharedMediaFolderService;
    private readonly BeutlApiApplication? _api;
    private readonly Func<CancellationToken, Task<GitIdentity?>>? _requestIdentity;
    private readonly INotificationService? _notifications;
    private readonly HashSet<string> _publishingFolders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cloningFolders = new(StringComparer.Ordinal);
    private bool _disposed;

    public EditorSettingsPageViewModel(GlobalConfiguration configuration)
        : this(
            configuration,
            sharedMediaFolderService: null,
            api: null,
            requestIdentity: null,
            notifications: null)
    {
    }

    internal EditorSettingsPageViewModel(
        GlobalConfiguration configuration,
        SharedMediaFolderService? sharedMediaFolderService,
        BeutlApiApplication? api,
        Func<CancellationToken, Task<GitIdentity?>>? requestIdentity,
        INotificationService? notifications)
    {
        EditorConfig config = configuration.EditorConfig;
        _config = config;
        _sharedMediaFolderService = sharedMediaFolderService;
        _api = api;
        _requestIdentity = requestIdentity;
        _notifications = notifications;
        AutoAdjustSceneDuration = SettingBinding.Bind(config.AutoAdjustSceneDuration, _disposables);
        SwapTimelineScrollDirection = SettingBinding.Bind(config.SwapTimelineScrollDirection, _disposables);
        SeekOnTimelineClick = SettingBinding.Bind(config.SeekOnTimelineClick, _disposables);
        ClampResizeToOriginalLength = SettingBinding.Bind(config.ClampResizeToOriginalLength, _disposables);
        ShowTimelineThumbnailsByDefault = SettingBinding.Bind(config.ShowTimelineThumbnailsByDefault, _disposables);
        EnablePointerLockInProperty = SettingBinding.Bind(config.EnablePointerLockInProperty, _disposables);
        AutoUnloadIdleProject = SettingBinding.Bind(config.AutoUnloadIdleProject, _disposables);
        IdleUnloadTimeoutMinutes = SettingBinding.Bind(
            config.IdleUnloadTimeoutMinutes, v => v, v => Math.Max(1, v), _disposables, showHeld: true);

        TimelineLayerSize = SettingBinding.Bind(
            config.TimelineLayerSize.GetObservable().Select(EditorConfig.GetTimelineLayerSizeIndex),
            config.SetTimelineLayerSizeFromIndex,
            _disposables);

        TimelineAutoScrollMode = SettingBinding.Bind(
            config.TimelineAutoScrollMode, v => (int)v, index => (TimelineAutoScrollMode)index, _disposables);

        TimeDisplayFormat = SettingBinding.BindIndex(config.TimeDisplayFormat, _disposables);

        if (_sharedMediaFolderService is not null)
            _sharedMediaFolderService.Changed += OnSharedMediaFolderServiceChanged;
        else
            config.SharedMediaFolders.CollectionChanged += OnSharedMediaFoldersChanged;
        RefreshSharedMediaFolders();
    }

    // Test seams: replace listing hosted repositories and cloning a folder, so settings tests need no server and no Git.
    internal Func<CancellationToken, AuthenticatedUser, Task<IReadOnlyList<GitRepositorySummary>>>?
        ListHostedMediaFoldersForTesting
    { get; set; }

    internal Func<string, string, BeutlApiApplication?, CancellationToken, Task<SharedMediaCloneResult>>?
        CloneHostedMediaFolderForTesting
    { get; set; }

    public ReactiveProperty<bool> AutoAdjustSceneDuration { get; }

    public ReactiveProperty<bool> SwapTimelineScrollDirection { get; }

    public ReactiveProperty<bool> SeekOnTimelineClick { get; }

    public ReactiveProperty<int> TimelineAutoScrollMode { get; }

    public ReactiveProperty<int> TimeDisplayFormat { get; }

    public ReactiveProperty<bool> ClampResizeToOriginalLength { get; }

    public ReactiveProperty<bool> ShowTimelineThumbnailsByDefault { get; }

    public ReactiveProperty<int> TimelineLayerSize { get; }

    public ReactiveProperty<bool> EnablePointerLockInProperty { get; }

    public ReactiveProperty<bool> AutoUnloadIdleProject { get; }

    public ReactiveProperty<int> IdleUnloadTimeoutMinutes { get; }

    public ObservableCollection<SharedMediaFolderRowViewModel> SharedMediaFolderRows { get; } = [];

    public string AddSharedMediaFolder(string folderPath)
        => SharedMediaFolderNaming.Add(_config.SharedMediaFolders, folderPath);

    public void SetSharedMediaFolderLocation(string name, string folderPath)
        => SharedMediaFolderNaming.SetLocation(_config.SharedMediaFolders, name, folderPath);

    public void RemoveSharedMediaFolder(string name)
        => _config.SharedMediaFolders.Remove(name);

    public async Task<HostedMediaFolderListResult> LoadHostedMediaFoldersAsync(CancellationToken cancellationToken)
    {
        if (_api is not { } api || api.AuthenticatedUser.Value is not { } owner)
            return new HostedMediaFolderListResult.SignedOut();

        IReadOnlyList<GitRepositorySummary> repositories;
        try
        {
            repositories = ListHostedMediaFoldersForTesting is { } list
                ? await list(cancellationToken, owner)
                : await api.GetResource<HostedGitRepositoryService>().ListAsync(cancellationToken, owner);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HostedGitApiException ex)
        {
            return new HostedMediaFolderListResult.Failed(ex.Message);
        }
        catch (Exception)
        {
            return new HostedMediaFolderListResult.Failed(Strings.HostedGit_RequestFailed);
        }

        SharedMediaFolders folders = _sharedMediaFolderService?.Current ?? _config.CreateSharedMediaFolders();
        // Only a folder still on disk holds its repository: the remotes are learned in the background and can outlive a
        // folder deleted since.
        var remoteIds = new HashSet<Guid>();
        foreach ((string name, string remote) in folders.Remotes)
        {
            if (HostedGitRemoteUrl.TryGetRepositoryId(remote, out Guid id) && Directory.Exists(folders.GetLocation(name)))
                remoteIds.Add(id);
        }

        var candidates = new List<GitRepositorySummary>();
        foreach (GitRepositorySummary repository in repositories)
        {
            if (!SharedMediaHostedRepositories.IsMedia(repository)
                || !SharedMediaFolders.IsValidName(repository.Name)
                || (Guid.TryParseExact(repository.Id, "D", out Guid repositoryId)
                    && remoteIds.Contains(repositoryId))
                || IsOccupied(folders.GetLocation(repository.Name)))
            {
                continue;
            }

            candidates.Add(repository);
        }

        candidates.Sort(static (left, right) =>
            StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        return new HostedMediaFolderListResult.Loaded(candidates);
    }

    // An empty folder can still take a download, as the cloner fills it; anything else at the location cannot.
    private static bool IsOccupied(string location)
    {
        try
        {
            return File.Exists(location)
                || (Directory.Exists(location) && Directory.EnumerateFileSystemEntries(location).Any());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public async Task CloneHostedMediaFolderAsync(GitRepositorySummary repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        if (_sharedMediaFolderService is not { } service
            || _notifications is not { } notifications
            || !_cloningFolders.Add(repository.Name))
        {
            return;
        }

        try
        {
            notifications.ShowInformation(
                Strings.SharedMediaFolder,
                string.Format(SettingsStrings.SharedMediaFolder_Cloning, repository.Name));
            SharedMediaCloneResult result = CloneHostedMediaFolderForTesting is { } clone
                ? await clone(repository.Name, repository.Url, _api, CancellationToken.None)
                : await service.CloneAsync(repository.Name, repository.Url, _api, CancellationToken.None);
            switch (result)
            {
                case SharedMediaCloneResult.Cloned cloned:
                    SharedMediaFolderNaming.SetLocation(_config.SharedMediaFolders, repository.Name, cloned.Location);
                    notifications.ShowSuccess(
                        Strings.SharedMediaFolder,
                        string.Format(SettingsStrings.SharedMediaFolder_Cloned, repository.Name, cloned.Location));
                    break;
                case SharedMediaCloneResult.FoundExisting found:
                    SharedMediaFolderNaming.SetLocation(_config.SharedMediaFolders, repository.Name, found.Location);
                    notifications.ShowSuccess(
                        Strings.SharedMediaFolder,
                        string.Format(SettingsStrings.SharedMediaFolder_Cloned, repository.Name, found.Location));
                    break;
                case SharedMediaCloneResult.Canceled:
                    break;
                case SharedMediaCloneResult.SignInRequired:
                    notifications.ShowError(
                        Strings.SharedMediaFolder,
                        SettingsStrings.SharedMediaFolder_CloneSignIn);
                    break;
                case SharedMediaCloneResult.Failed failed:
                    notifications.ShowError(
                        Strings.SharedMediaFolder,
                        string.Format(
                            SettingsStrings.SharedMediaFolder_CloneFailed, repository.Name, failed.Reason));
                    break;
            }
        }
        catch (Exception ex)
        {
            notifications.ShowError(
                Strings.SharedMediaFolder,
                string.Format(SettingsStrings.SharedMediaFolder_CloneFailed, repository.Name, ex.Message));
        }
        finally
        {
            _cloningFolders.Remove(repository.Name);
        }
    }

    public async Task PublishSharedMediaFolderAsync(SharedMediaFolderRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (_sharedMediaFolderService is not { } service
            || _notifications is not { } notifications
            || !_publishingFolders.Add(row.Name))
            return;

        try
        {
            notifications.ShowInformation(
                Strings.SharedMediaFolder,
                string.Format(SettingsStrings.SharedMediaFolder_Publishing, row.Name));
            SharedMediaPublishResult result = await service.PublishAsync(
                row.Name,
                _api,
                _requestIdentity,
                progress: null,
                CancellationToken.None);
            switch (result)
            {
                case SharedMediaPublishResult.Published published:
                    notifications.ShowSuccess(
                        Strings.SharedMediaFolder,
                        string.Format(SettingsStrings.SharedMediaFolder_Published, row.Name, published.Remote));
                    break;
                case SharedMediaPublishResult.SignInRequired:
                    notifications.ShowError(
                        Strings.SharedMediaFolder,
                        string.Format(SettingsStrings.SharedMediaFolder_PublishSignIn, row.Name));
                    break;
                case SharedMediaPublishResult.InsideAnotherRepository:
                    notifications.ShowWarning(
                        Strings.SharedMediaFolder,
                        string.Format(SettingsStrings.SharedMediaFolder_PublishInsideRepository, row.Name));
                    break;
                case SharedMediaPublishResult.AlreadyHasRemote:
                    break;
                case SharedMediaPublishResult.Failed failed:
                    notifications.ShowError(
                        Strings.SharedMediaFolder,
                        string.Format(SettingsStrings.SharedMediaFolder_PublishFailed, row.Name, failed.Reason));
                    break;
            }
        }
        catch (Exception ex)
        {
            notifications.ShowError(
                Strings.SharedMediaFolder,
                string.Format(SettingsStrings.SharedMediaFolder_PublishFailed, row.Name, ex.Message));
        }
        finally
        {
            _publishingFolders.Remove(row.Name);
        }
    }

    private void OnSharedMediaFoldersChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => RefreshSharedMediaFolders();

    private void OnSharedMediaFolderServiceChanged(object? sender, SharedMediaFoldersChangedEventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnSharedMediaFolderServiceChanged(sender, e));
            return;
        }

        if (!_disposed)
            RefreshSharedMediaFolders();
    }

    private void RefreshSharedMediaFolders()
    {
        SharedMediaFolderRows.Clear();
        foreach ((string name, string location) in _config.SharedMediaFolders)
        {
            string? remote = _sharedMediaFolderService?.Current.GetRemote(name);
            SharedMediaFolderRows.Add(new SharedMediaFolderRowViewModel(name, location, remote));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_sharedMediaFolderService is not null)
            _sharedMediaFolderService.Changed -= OnSharedMediaFolderServiceChanged;
        else
            _config.SharedMediaFolders.CollectionChanged -= OnSharedMediaFoldersChanged;
        _disposables.Dispose();
    }
}
