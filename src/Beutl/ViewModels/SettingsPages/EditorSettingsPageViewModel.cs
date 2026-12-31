using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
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
using Beutl.Services.ExportNotifications;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using FluentIcon = FluentIcons.Common.Icon;
using HostedListStateType = Beutl.ViewModels.SettingsPages.HostedListState;

namespace Beutl.ViewModels.SettingsPages;

// The download state a row shows while its shared media folder is downloading, and its last failure.
public abstract class SharedMediaRowViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly TimeSpan ProgressUpdateInterval = TimeSpan.FromMilliseconds(100);
    private readonly object _updateSync = new();
    private readonly CancellationTokenSource _lifetime = new();
    private SharedMediaDownload? _download;
    private CancellationTokenSource? _delayCancellation;
    private bool _updateScheduled;
    private bool _pendingUpdate;
    private DateTime _lastUpdateUtc = DateTime.MinValue;
    private bool _disposed;
    private string? _downloadDestination;
    private string? _progressText = SettingsStrings.SharedMediaFolder_DownloadPreparing;
    private int? _percentage;
    private bool _isCanceling;
    private string? _failureText;

    internal SharedMediaRowViewModel(string name, GitRepositorySummary? repository, SharedMediaFolderService? service)
    {
        Name = name;
        Repository = repository;
        if (service is not null)
        {
            // A failure shows where Download can try again; a running download shows on its folder's row whoever
            // started it, so it can always be canceled.
            string? failure = repository is null ? null : service.GetLastDownloadFailure(name);
            if (!string.IsNullOrEmpty(failure))
                _failureText = string.Format(SettingsStrings.SharedMediaFolder_DownloadFailedOnRow, failure);
            if (service.FindDownload(name) is { } download)
            {
                _download = download;
                _downloadDestination = download.Destination;
                _progressText = FormatProgress(download);
                _percentage = download.Percentage;
                _isCanceling = download.IsCanceling;
                download.Changed += OnDownloadChanged;
            }
        }
    }

    public string Name { get; }

    internal GitRepositorySummary? Repository { get; }

    public bool CanDownload => Repository is not null;

    public bool CanStartDownload => CanDownload && !IsDownloading;

    public bool ShowsDownloadArea => CanDownload || IsDownloading;

    public bool IsDownloading => _download is not null;

    public string? DownloadDestination => _downloadDestination;

    public string? ProgressText => _progressText;

    public int? Percentage => _percentage;

    public bool IsCanceling => _isCanceling;

    public string? FailureText => _failureText;

    public bool HasFailure => FailureText is not null;

    public bool IsIndeterminate => Percentage is null;

    public double ProgressValue => Percentage ?? 0;

    public string PercentageText => Percentage is { } percentage ? $"{percentage}%" : string.Empty;

    public bool CanCancel => !IsCanceling;

    public string DownloadNamedText => string.Format(SettingsStrings.SharedMediaFolder_DownloadNamed, Name);

    // While the folder downloads, the row says where to and how far.
    public string Description => IsDownloading && DownloadDestination is { } destination
        ? string.Format(SettingsStrings.SharedMediaFolder_DownloadingTo, destination)
        : IdleDescription;

    public object? DescriptionLine => IsDownloading ? ProgressText : IdleLine;

    protected abstract string IdleDescription { get; }

    protected abstract object? IdleLine { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Cancel()
    {
        _download?.Cancel();
    }

    public void Dispose()
    {
        lock (_updateSync)
        {
            if (_disposed)
                return;
            _disposed = true;
            _delayCancellation?.Cancel();
            _delayCancellation?.Dispose();
            _delayCancellation = null;
        }

        if (_download is not null)
        {
            _download.Changed -= OnDownloadChanged;
            _download = null;
        }

        _lifetime.Cancel();
        _lifetime.Dispose();
        PropertyChanged = null;
    }

    protected void RaisePropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    protected virtual void OnDownloadStateChanged()
    {
        RaisePropertyChanged(nameof(Description));
        RaisePropertyChanged(nameof(DescriptionLine));
    }

    // A second line in a theme color; OptionsDisplayItem shows a string line in the secondary color only.
    protected static TextBlock CreateSecondLine(string text, string brushResource)
        => new()
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeight.Normal,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension(brushResource),
        };

    private static string FormatProgress(SharedMediaDownload download)
        => download.IsCanceling
            ? SettingsStrings.SharedMediaFolder_DownloadCanceling
            : download.ProgressText ?? SettingsStrings.SharedMediaFolder_DownloadPreparing;

    private void OnDownloadChanged(object? sender, EventArgs e)
    {
        if (sender is not SharedMediaDownload download)
            return;
        RequestDownloadUpdate(download.IsCanceling);
    }

    private void RequestDownloadUpdate(bool immediate)
    {
        if (_disposed)
            return;
        // Read under the lock: disposing the row disposes the source, and this runs on Git's output thread.
        CancellationToken delayToken = default;
        TimeSpan wait;
        lock (_updateSync)
        {
            if (_disposed)
                return;
            if (_updateScheduled)
            {
                _pendingUpdate = true;
                if (!immediate)
                    return;

                // A cancel must not wait behind the progress throttle.
                _delayCancellation?.Cancel();
                _delayCancellation?.Dispose();
                _delayCancellation = null;
                _pendingUpdate = false;
                _lastUpdateUtc = DateTime.UtcNow;
                wait = TimeSpan.Zero;
            }
            else
            {
                DateTime now = DateTime.UtcNow;
                TimeSpan since = now - _lastUpdateUtc;
                wait = immediate || since >= ProgressUpdateInterval
                    ? TimeSpan.Zero
                    : ProgressUpdateInterval - since;
                _updateScheduled = true;
                _lastUpdateUtc = now + wait;
                if (wait > TimeSpan.Zero)
                {
                    _delayCancellation?.Cancel();
                    _delayCancellation?.Dispose();
                    _delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                    delayToken = _delayCancellation.Token;
                }
            }
        }

        if (wait <= TimeSpan.Zero)
        {
            Dispatcher.UIThread.Post(ApplyPendingDownloadUpdate, DispatcherPriority.Background);
        }
        else
        {
            _ = ApplyAfterDelayAsync(wait, delayToken);
        }
    }

    private async Task ApplyAfterDelayAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (_disposed || cancellationToken.IsCancellationRequested)
            return;
        Dispatcher.UIThread.Post(ApplyPendingDownloadUpdate, DispatcherPriority.Background);
    }

    private void ApplyPendingDownloadUpdate()
    {
        if (_disposed)
            return;
        SharedMediaDownload? download = _download;
        if (download is null)
        {
            lock (_updateSync)
            {
                _delayCancellation?.Dispose();
                _delayCancellation = null;
                _updateScheduled = false;
                _pendingUpdate = false;
            }

            return;
        }

        lock (_updateSync)
        {
            _delayCancellation?.Dispose();
            _delayCancellation = null;
            _pendingUpdate = false;
        }

        ApplyDownloadState(download);
        bool again;
        lock (_updateSync)
        {
            _updateScheduled = false;
            again = _pendingUpdate;
            _pendingUpdate = false;
        }

        if (again && !_disposed)
            RequestDownloadUpdate(immediate: download.IsCanceling);
    }

    private void ApplyDownloadState(SharedMediaDownload download)
    {
        string? destination = download.Destination;
        string? progress = FormatProgress(download);
        int? percentage = download.Percentage;
        bool canceling = download.IsCanceling;
        bool changed = false;
        if (!string.Equals(_downloadDestination, destination, StringComparison.Ordinal))
        {
            _downloadDestination = destination;
            RaisePropertyChanged(nameof(DownloadDestination));
            changed = true;
        }

        if (!string.Equals(_progressText, progress, StringComparison.Ordinal))
        {
            _progressText = progress;
            RaisePropertyChanged(nameof(ProgressText));
            changed = true;
        }

        if (_percentage != percentage)
        {
            _percentage = percentage;
            RaisePropertyChanged(nameof(Percentage));
            RaisePropertyChanged(nameof(IsIndeterminate));
            RaisePropertyChanged(nameof(ProgressValue));
            RaisePropertyChanged(nameof(PercentageText));
            changed = true;
        }

        if (_isCanceling != canceling)
        {
            _isCanceling = canceling;
            RaisePropertyChanged(nameof(IsCanceling));
            RaisePropertyChanged(nameof(CanCancel));
            changed = true;
        }

        if (changed)
            OnDownloadStateChanged();
    }
}

public sealed class SharedMediaFolderRowViewModel : SharedMediaRowViewModel
{
    private readonly object? _idleLine;
    private readonly TextBlock? _failureLine;

    internal SharedMediaFolderRowViewModel(
        string name,
        string location,
        string? remote = null,
        GitRepositorySummary? repository = null,
        SharedMediaFolderService? service = null,
        bool needsPublish = false)
        : base(name, repository, service)
    {
        Location = location;
        IsMissing = !Directory.Exists(location);
        Remote = string.IsNullOrEmpty(remote) ? null : remote;
        IsHostedRemote = Remote is not null && HostedGitRemoteUrl.TryGetRepositoryId(Remote, out _);
        NeedsPublish = !IsMissing && needsPublish && IsHostedRemote;
        RepositoryText = Remote is null
            ? null
            : NeedsPublish
                ? SettingsStrings.SharedMediaFolder_NotPublished
                : IsHostedRemote
                    ? SettingsStrings.SharedMediaFolder_SyncedWithHostedGit
                    : string.Format(SettingsStrings.SharedMediaFolder_Repository, Remote);
        _idleLine = IsMissing && CanDownload
            ? CreateSecondLine(SettingsStrings.SharedMediaFolder_MissingCanDownload, "WarningBrush")
            : NeedsPublish
                ? CreateSecondLine(SettingsStrings.SharedMediaFolder_NotPublished, "WarningBrush")
                : RepositoryText;
        _failureLine = IsMissing && FailureText is { } failure
            ? CreateSecondLine(failure, "ErrorBrush")
            : null;
    }

    public string Location { get; }

    public bool IsMissing { get; }

    public string? Remote { get; }

    public bool HasRemote => Remote is not null;

    public bool IsHostedRemote { get; }

    // A Beutl Hosted Git folder whose first upload did not finish: it has an origin but no upstream yet.
    public bool NeedsPublish { get; }

    public string? RepositoryText { get; }

    public bool CanPublish => !IsMissing && (!HasRemote || NeedsPublish);

    public bool CanStartPublish => CanPublish && !NeedsPublish;

    public bool CanFinishPublishing => !IsMissing && NeedsPublish;

    public bool ShowStateLabel => IsMissing && !CanDownload && !IsDownloading;

    protected override string IdleDescription => Location;

    protected override object? IdleLine => _failureLine ?? _idleLine;
}

public sealed class HostedMediaFolderRowViewModel : SharedMediaRowViewModel
{
    private readonly TextBlock? _failureLine;

    internal HostedMediaFolderRowViewModel(GitRepositorySummary repository, SharedMediaFolderService? service)
        : base(repository.Name, repository, service)
    {
        _failureLine = FailureText is { } failure ? CreateSecondLine(failure, "ErrorBrush") : null;
    }

    // A running download whose folder is neither registered nor listed, such as one Missing Media started from
    // another remote: the row lasts while it runs, for its progress and Cancel.
    internal HostedMediaFolderRowViewModel(string name, SharedMediaFolderService service)
        : base(name, repository: null, service)
    {
    }

    public string? Remote => Repository?.Url;

    protected override string IdleDescription => SettingsStrings.SharedMediaFolder_OnHostedGit;

    protected override object? IdleLine => _failureLine;

    public FluentIcon Icon => HasFailure
        ? FluentIcon.CloudError
        : IsDownloading
            ? FluentIcon.CloudArrowDown
            : FluentIcon.Cloud;

    protected override void OnDownloadStateChanged()
    {
        base.OnDownloadStateChanged();
        RaisePropertyChanged(nameof(Icon));
        RaisePropertyChanged(nameof(HasFailure));
    }
}

public abstract record HostedMediaFolderListResult
{
    private HostedMediaFolderListResult()
    {
    }

    public sealed record SignedOut : HostedMediaFolderListResult;

    public sealed record Failed(string Message) : HostedMediaFolderListResult;

    internal sealed record Loaded(IReadOnlyList<GitRepositorySummary> Candidates) : HostedMediaFolderListResult;
}

public abstract record HostedListState
{
    private HostedListState()
    {
    }

    public sealed record Idle : HostedListState;

    public sealed record Loading : HostedListState;

    public sealed record Failed(string Message) : HostedListState;
}

public sealed class EditorSettingsPageViewModel : IDisposable
{
    // The order the page lists the layer heights in.
    private static readonly Beutl.Configuration.TimelineLayerSize[] s_timelineLayerSizeOrder =
    [
        Beutl.Configuration.TimelineLayerSize.Small,
        Beutl.Configuration.TimelineLayerSize.Medium,
        Beutl.Configuration.TimelineLayerSize.Large
    ];

    private readonly CompositeDisposable _disposables = [];
    private readonly EditorConfig _config;
    private readonly SharedMediaFolderService? _sharedMediaFolderService;
    private readonly BeutlApiApplication? _api;
    private readonly Func<CancellationToken, Task<GitIdentity?>>? _requestIdentity;
    private readonly INotificationService? _notifications;
    private readonly HashSet<string> _publishingFolders = new(StringComparer.Ordinal);
    private readonly IDisposable? _authenticatedUserSubscription;
    private readonly ExportNotifier? _exportNotifier;
    private IReadOnlyList<GitRepositorySummary> _listedHostedRepositories = [];
    private CancellationTokenSource? _hostedListCancellation;
    private CancellationTokenSource? _loadingRowDelayCancellation;
    private AuthenticatedUser? _authenticatedUser;
    private bool _authenticatedUserSubscriptionInitialized;
    private int _hostedLoadVersion;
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
        INotificationService? notifications,
        ExportNotifier? exportNotifier = null)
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
        ClippingMarkThreshold = SettingBinding.Bind(
            config.ClippingMarkThreshold, v => Math.Round(v, 2), v => (float)v, _disposables, showHeld: true);
        EnablePointerLockInProperty = SettingBinding.Bind(config.EnablePointerLockInProperty, _disposables);
        _exportNotifier = exportNotifier;
        NotifiesExportEnd = SettingBinding.Bind(config.NotifiesExportEnd, _disposables);
        ShowsNotificationsTurnedOff = (exportNotifier?.IsTurnedOff ?? Observable.Return(false))
            .CombineLatest(NotifiesExportEnd, static (isTurnedOff, wanted) => isTurnedOff && wanted)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        // No folder is the location used last. The text is not set back while typed, so a path keeps its spaces.
        DefaultProjectDirectory = SettingBinding.Bind(
            config.DefaultProjectDirectory,
            static value => value ?? string.Empty,
            static value => string.IsNullOrWhiteSpace(value) ? null : value.Trim(),
            _disposables);
        // Looked for off the UI thread: a folder on a network drive that does not answer takes seconds to be found missing.
        IsDefaultProjectDirectoryMissing = config.DefaultProjectDirectory.GetObservable()
            .Select(static directory => Task.Run(() => directory is not null
                && !(Path.IsPathFullyQualified(directory) && Directory.Exists(directory))))
            .Switch()
            .ObserveOnUIDispatcher()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        AutoUnloadIdleProject = SettingBinding.Bind(config.AutoUnloadIdleProject, _disposables);
        IdleUnloadTimeoutMinutes = SettingBinding.Bind(
            config.IdleUnloadTimeoutMinutes, v => v, v => Math.Max(1, v), _disposables, showHeld: true);

        TimelineLayerSize = SettingBinding.BindIndex(config.TimelineLayerSize, s_timelineLayerSizeOrder, _disposables);

        TimelineAutoScrollMode = SettingBinding.BindIndex(config.TimelineAutoScrollMode, _disposables);

        TimeDisplayFormat = SettingBinding.BindIndex(config.TimeDisplayFormat, _disposables);

        FileDoubleClickAction = SettingBinding.BindIndex(config.FileDoubleClickAction, _disposables);

        if (_sharedMediaFolderService is not null)
        {
            _sharedMediaFolderService.Changed += OnSharedMediaFolderServiceChanged;
            _sharedMediaFolderService.DownloadsChanged += OnSharedMediaFolderServiceChanged;
        }
        else
        {
            config.SharedMediaFolders.CollectionChanged += OnSharedMediaFoldersChanged;
        }

        if (_api is not null)
        {
            _authenticatedUser = _api.AuthenticatedUser.Value;
            _authenticatedUserSubscription = _api.AuthenticatedUser.Subscribe(OnAuthenticatedUserChanged);
        }

        RefreshSharedMediaFolders();
    }

    // The page shows, or the user comes back to it, perhaps from the settings of the system.
    internal void UpdateNotifications() => _ = _exportNotifier?.UpdateIsTurnedOffAsync();

    public void OpenSystemSettings() => _exportNotifier?.OpenSystemSettings();

    // Test seams: replace listing hosted repositories and cloning a folder, so settings tests need no server and no Git.
    internal Func<CancellationToken, AuthenticatedUser, Task<IReadOnlyList<GitRepositorySummary>>>?
        ListHostedMediaFoldersForTesting
    { get; set; }

    // How long a list may take before the row that says so shows. A test ends the wait itself.
    internal Func<CancellationToken, Task> WaitBeforeLoadingRow { get; set; } = static token => Task.Delay(500, token);

    internal Func<string, string, string, BeutlApiApplication?, CancellationToken, Task<SharedMediaCloneResult>>?
        CloneHostedMediaFolderForTesting
    { get; set; }

    public ReactiveProperty<bool> AutoAdjustSceneDuration { get; }

    public ReactiveProperty<bool> SwapTimelineScrollDirection { get; }

    public ReactiveProperty<bool> SeekOnTimelineClick { get; }

    public ReactiveProperty<int> TimelineAutoScrollMode { get; }

    public ReactiveProperty<int> TimeDisplayFormat { get; }

    public ReactiveProperty<int> FileDoubleClickAction { get; }

    public ReactiveProperty<bool> ClampResizeToOriginalLength { get; }

    public ReactiveProperty<bool> ShowTimelineThumbnailsByDefault { get; }

    public ReactiveProperty<double> ClippingMarkThreshold { get; }

    public ReactiveProperty<int> TimelineLayerSize { get; }

    public ReactiveProperty<bool> EnablePointerLockInProperty { get; }

    public ReactiveProperty<bool> NotifiesExportEnd { get; }

    // The system keeps the notifications from the user, who wants them here.
    public ReadOnlyReactivePropertySlim<bool> ShowsNotificationsTurnedOff { get; }

    public ReactiveProperty<string> DefaultProjectDirectory { get; }

    /// <summary>Gets whether the settings name a folder for new projects that is not there, or not a full path.</summary>
    public ReadOnlyReactivePropertySlim<bool> IsDefaultProjectDirectoryMissing { get; }

    public ReactiveProperty<bool> AutoUnloadIdleProject { get; }

    public ReactiveProperty<int> IdleUnloadTimeoutMinutes { get; }

    public ObservableCollection<SharedMediaFolderRowViewModel> SharedMediaFolderRows { get; } = [];

    public ObservableCollection<HostedMediaFolderRowViewModel> HostedMediaFolderRows { get; } = [];

    public ReactivePropertySlim<HostedListState> HostedListState { get; } = new(new HostedListStateType.Idle());

    public ReactivePropertySlim<bool> IsHostedListLoadingRowVisible { get; } = new(false);

    public ReactivePropertySlim<bool> IsHostedListFailed { get; } = new(false);

    public ReactivePropertySlim<string?> HostedListFailureMessage { get; } = new(null);

    internal string DownloadDefaultRoot
        => _sharedMediaFolderService?.Current.DefaultRoot ?? _config.CreateSharedMediaFolders().DefaultRoot;

    public string AddSharedMediaFolder(string folderPath)
        => SharedMediaFolderNaming.Add(_config.SharedMediaFolders, folderPath);

    public void SetSharedMediaFolderLocation(string name, string folderPath)
        => SharedMediaFolderNaming.SetLocation(_config.SharedMediaFolders, name, folderPath);

    public void RemoveSharedMediaFolder(string name)
        => _config.SharedMediaFolders.Remove(name);

    // The page asks when it is attached, and signing in asks again: the list changes with the account.
    public void LoadHostedMediaFolders()
    {
        _ = LoadHostedMediaFoldersAsync();
    }

    public async Task LoadHostedMediaFoldersAsync()
    {
        if (_disposed)
            return;
        CancelHostedListRequest();
        var cancellation = new CancellationTokenSource();
        // Read once: canceling a request also disposes its source.
        CancellationToken token = cancellation.Token;
        _hostedListCancellation = cancellation;
        int version = ++_hostedLoadVersion;
        SetHostedListState(new HostedListStateType.Loading());
        StartLoadingRowDelay(version);
        HostedMediaFolderListResult result;
        try
        {
            result = await LoadHostedMediaFoldersAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }

        // A list that arrives after its request was canceled or replaced, as by signing out, stays away.
        if (_disposed || token.IsCancellationRequested || version != _hostedLoadVersion)
            return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyHostedMediaFolderList(result, cancellation);
        }
        else
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed || token.IsCancellationRequested || version != _hostedLoadVersion)
                    return;
                ApplyHostedMediaFolderList(result, cancellation);
            });
        }
    }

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
                || SharedMediaFolderService.IsDestinationOccupied(folders.GetLocation(repository.Name)))
            {
                continue;
            }

            candidates.Add(repository);
        }

        candidates.Sort(static (left, right) =>
            StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        return new HostedMediaFolderListResult.Loaded(candidates);
    }

    internal IReadOnlyList<string> GetDownloadDestinations(SharedMediaRowViewModel row)
        => _sharedMediaFolderService?.GetDownloadDestinations(row.Name) ?? [];

    internal Task<string> ResolvePickedDestinationAsync(
        SharedMediaRowViewModel row, string pickedFolder, CancellationToken cancellationToken = default)
    {
        if (_sharedMediaFolderService is not { } service || row.Repository is not { } repository
            || string.IsNullOrEmpty(repository.Url))
        {
            return Task.FromResult(pickedFolder);
        }

        return service.ResolvePickedDestinationAsync(row.Name, repository.Url, pickedFolder, cancellationToken);
    }

    public async Task DownloadAsync(SharedMediaRowViewModel row, string destination)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (_sharedMediaFolderService is not { } service || row.Repository is not { } repository)
            return;

        SharedMediaCloneResult result;
        try
        {
            if (CloneHostedMediaFolderForTesting is { } clone)
            {
                result = await service.CloneWithOverrideAsync(
                    row.Name,
                    repository.Url,
                    destination,
                    _api,
                    (name, remote, destinationFolder, _, api, cancellationToken) =>
                        clone(name, remote, destinationFolder, api, cancellationToken),
                    CancellationToken.None);
            }
            else
            {
                result = await service.CloneAsync(
                    row.Name, repository.Url, destination, _api, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _notifications?.ShowError(
                Strings.SharedMediaFolder,
                string.Format(SettingsStrings.SharedMediaFolder_CloneFailed, row.Name, ex.Message));
            return;
        }

        switch (result)
        {
            case SharedMediaCloneResult.Cloned cloned:
                _notifications?.ShowSuccess(
                    Strings.SharedMediaFolder,
                    string.Format(SettingsStrings.SharedMediaFolder_Cloned, row.Name, cloned.Location));
                break;
            case SharedMediaCloneResult.FoundExisting found:
                _notifications?.ShowInformation(
                    Strings.SharedMediaFolder,
                    string.Format(SettingsStrings.SharedMediaFolder_FoundExisting, row.Name, found.Location));
                break;
            case SharedMediaCloneResult.Failed failed:
                _notifications?.ShowError(
                    Strings.SharedMediaFolder,
                    string.Format(SettingsStrings.SharedMediaFolder_CloneFailed, row.Name, failed.Reason));
                break;
            case SharedMediaCloneResult.SignInRequired:
                _notifications?.ShowError(
                    Strings.SharedMediaFolder,
                    SettingsStrings.SharedMediaFolder_CloneSignIn);
                break;
            case SharedMediaCloneResult.Canceled:
                break;
        }
    }

    public void CancelDownload(SharedMediaRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        _sharedMediaFolderService?.FindDownload(row.Name)?.Cancel();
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
                case SharedMediaPublishResult.AlreadyHasRemote alreadyHasRemote:
                    notifications.ShowWarning(
                        Strings.SharedMediaFolder,
                        string.Format(
                            SettingsStrings.SharedMediaFolder_PublishAlreadyHasRemote,
                            row.Name,
                            alreadyHasRemote.Remote));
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

    private void ApplyHostedMediaFolderList(
        HostedMediaFolderListResult result, CancellationTokenSource cancellation)
    {
        if (ReferenceEquals(_hostedListCancellation, cancellation))
        {
            _hostedListCancellation = null;
            cancellation.Dispose();
        }

        switch (result)
        {
            case HostedMediaFolderListResult.Loaded loaded:
                _listedHostedRepositories = loaded.Candidates;
                SetHostedListState(new HostedListStateType.Idle());
                break;
            case HostedMediaFolderListResult.Failed failed:
                _listedHostedRepositories = [];
                SetHostedListState(new HostedListStateType.Failed(failed.Message));
                break;
            case HostedMediaFolderListResult.SignedOut:
                _listedHostedRepositories = [];
                SetHostedListState(new HostedListStateType.Idle());
                break;
        }

        RefreshSharedMediaFolders();
    }

    private void SetHostedListState(HostedListState state)
    {
        HostedListState.Value = state;
        IsHostedListFailed.Value = state is HostedListStateType.Failed;
        HostedListFailureMessage.Value = state is HostedListStateType.Failed failed ? failed.Message : null;
        IsHostedListLoadingRowVisible.Value = false;
        if (state is not HostedListStateType.Loading)
            CancelLoadingRowDelay();
    }

    private void StartLoadingRowDelay(int version)
    {
        CancelLoadingRowDelay();
        var cancellation = new CancellationTokenSource();
        _loadingRowDelayCancellation = cancellation;
        _ = ShowLoadingRowAfterDelayAsync(version, cancellation.Token);
    }

    private void CancelLoadingRowDelay() => CancelAndDispose(ref _loadingRowDelayCancellation);

    private void CancelHostedListRequest() => CancelAndDispose(ref _hostedListCancellation);

    private static void CancelAndDispose(ref CancellationTokenSource? source)
    {
        CancellationTokenSource? cancellation = source;
        source = null;
        if (cancellation is null)
            return;
        cancellation.Cancel();
        cancellation.Dispose();
    }

    private async Task ShowLoadingRowAfterDelayAsync(int version, CancellationToken cancellationToken)
    {
        try
        {
            await WaitBeforeLoadingRow(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_disposed
                || cancellationToken.IsCancellationRequested
                || version != _hostedLoadVersion
                || HostedListState.Value is not HostedListStateType.Loading)
            {
                return;
            }

            IsHostedListLoadingRowVisible.Value = true;
        });
    }

    private void OnAuthenticatedUserChanged(AuthenticatedUser? user)
    {
        if (!_authenticatedUserSubscriptionInitialized)
        {
            _authenticatedUserSubscriptionInitialized = true;
            _authenticatedUser = user;
            return;
        }

        if (ReferenceEquals(_authenticatedUser, user))
            return;
        _authenticatedUser = user;
        Dispatcher.UIThread.Post(() => ApplyAuthenticatedUserChange(user));
    }

    private void ApplyAuthenticatedUserChange(AuthenticatedUser? user)
    {
        if (_disposed)
            return;
        if (user is not null)
        {
            LoadHostedMediaFolders();
            return;
        }

        _hostedLoadVersion++;
        CancelHostedListRequest();
        _listedHostedRepositories = [];
        SetHostedListState(new HostedListStateType.Idle());
        RefreshSharedMediaFolders();
    }

    private void OnSharedMediaFoldersChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => RefreshSharedMediaFolders();

    // For its folders and its downloads alike.
    private void OnSharedMediaFolderServiceChanged(object? sender, EventArgs e)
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
        if (_disposed)
            return;
        foreach (SharedMediaFolderRowViewModel row in SharedMediaFolderRows)
            row.Dispose();
        SharedMediaFolderRows.Clear();
        foreach (HostedMediaFolderRowViewModel row in HostedMediaFolderRows)
            row.Dispose();
        HostedMediaFolderRows.Clear();

        IReadOnlyList<GitRepositorySummary> listed = _listedHostedRepositories;
        var byName = new Dictionary<string, GitRepositorySummary>(StringComparer.Ordinal);
        foreach (GitRepositorySummary repository in listed)
            byName.TryAdd(repository.Name, repository);

        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string name, string location) in _config.SharedMediaFolders)
        {
            string? remote = _sharedMediaFolderService?.Current.GetRemote(name);
            bool needsPublish = _sharedMediaFolderService?.Current.UnpublishedHostedFolders.Contains(name) == true;
            GitRepositorySummary? repository = !Directory.Exists(location)
                && byName.TryGetValue(name, out GitRepositorySummary? match)
                    ? match
                    : null;
            SharedMediaFolderRows.Add(new SharedMediaFolderRowViewModel(
                name, location, remote, repository, _sharedMediaFolderService, needsPublish));
            shown.Add(name);
        }

        foreach (GitRepositorySummary repository in listed)
        {
            if (!shown.Add(repository.Name))
                continue;
            HostedMediaFolderRows.Add(new HostedMediaFolderRowViewModel(repository, _sharedMediaFolderService));
        }

        // Every running download keeps a row, and with it Cancel: one from Missing Media or the notice can be for a
        // folder this list does not hold, and the list empties when signing out or failing to load.
        if (_sharedMediaFolderService is { } service)
        {
            foreach (SharedMediaDownload download in service.Downloads
                         .OrderBy(static download => download.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (shown.Add(download.Name))
                    HostedMediaFolderRows.Add(new HostedMediaFolderRowViewModel(download.Name, service));
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _authenticatedUserSubscription?.Dispose();
        CancelHostedListRequest();
        CancelLoadingRowDelay();
        if (_sharedMediaFolderService is not null)
        {
            _sharedMediaFolderService.Changed -= OnSharedMediaFolderServiceChanged;
            _sharedMediaFolderService.DownloadsChanged -= OnSharedMediaFolderServiceChanged;
        }
        else
        {
            _config.SharedMediaFolders.CollectionChanged -= OnSharedMediaFoldersChanged;
        }

        foreach (SharedMediaFolderRowViewModel row in SharedMediaFolderRows)
            row.Dispose();
        foreach (HostedMediaFolderRowViewModel row in HostedMediaFolderRows)
            row.Dispose();
        HostedListState.Dispose();
        IsHostedListLoadingRowVisible.Dispose();
        IsHostedListFailed.Dispose();
        HostedListFailureMessage.Dispose();
        _disposables.Dispose();
    }
}
