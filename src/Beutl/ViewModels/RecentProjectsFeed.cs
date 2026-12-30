using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Threading;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor.Components.VersionControl.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Services.ProjectSync;
using Beutl.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels;

// The entries of a recent-projects list, kept in the list it is given: the recent project files, then the hosted
// repositories of the signed-in account that no listed project is a clone of. The start screen and the project list each
// keep one, the start screen only while it is shown. The start screen lists the files most recent first, and the project
// list leaves each where it is. Rows has them with the hosted repositories and the projects of the linked computers below,
// the cloud and each computer under a heading.
internal sealed class RecentProjectsFeed : IDisposable
{
    // Every picture stays decoded while it is listed, and the recent list has no end, so a list shows the most recent
    // ones only. The File menu still lists them all.
    internal const int MaxShownProjects = 100;

    private static readonly ILogger s_logger = Log.CreateLogger<RecentProjectsFeed>();
    private static readonly object s_sharedMediaMarkGate = new();
    private static readonly HashSet<(Guid RepositoryId, string AccountId)> s_sharedMediaMarks = [];

    private readonly ObservableCollection<RecentProjectItem> _items;
    private readonly ObservableCollection<object> _rows = [];
    // The projects of the linked computers that have any.
    private readonly List<(RemotePublicKey Computer, List<RecentProjectItem> Items)> _others = [];
    private readonly int? _thumbnailDecodeWidth;
    private readonly bool _keepsPlaces;
    private readonly SemaphoreSlim _remoteThumbnailGate = new(4, 4);
    private ViewConfig? _configuration;
    private MainViewModel? _repositoryOwner;
    private LoadedProjects? _pictures;
    private HostedRepositoryPickerViewModel? _repositorySource;
    private IDisposable? _repositoriesSubscription;
    private CancellationTokenSource? _repositoryScan;
    private IReadOnlyList<GitRepositorySummary> _hostedRepositories = [];
    private Dictionary<string, Guid> _localRepositories = new(StringComparer.Ordinal);
    private IReadOnlySet<Guid> _sharedMediaRepositories = new HashSet<Guid>();
    private SharedMediaFolderService? _sharedMediaFolders;
    private bool _deletingHostedRepository;
    private ProjectSyncOverview? _overview;

    // thumbnailDecodeWidth, when given, is the width the entries hold their pictures at. keepsPlaces lists the projects in
    // the order of ViewConfig.ProjectListOrder instead of most recent first, so that opening one moves no entry.
    public RecentProjectsFeed(
        ObservableCollection<RecentProjectItem> items, int? thumbnailDecodeWidth = null, bool keepsPlaces = false)
    {
        _items = items;
        _thumbnailDecodeWidth = thumbnailDecodeWidth;
        _keepsPlaces = keepsPlaces;
        Rows = new ReadOnlyObservableCollection<object>(_rows);
        _items.CollectionChanged += (_, _) => SyncRows();
    }

    // What a view lists: the entries, and headings (ProjectListHeading) between them as soon as the cloud or another computer
    // has projects.
    public ReadOnlyObservableCollection<object> Rows { get; }

    // Test seam: replaces asking the server to mark a shared media repository as media.
    internal Func<Guid, Task>? SetRepositoryKindForTesting { get; set; }

    // Lists the recent projects of configuration, and the hosted repositories of owner's account. A null
    // configuration lists nothing, and a null owner no hosted repository.
    public void Bind(ViewConfig? configuration, MainViewModel? owner)
    {
        // Only a feed that lists something takes renewed pictures, so the hidden start screen holds none.
        LoadedProjects? pictures = configuration is null ? null : owner?.ProjectService.Sessions.Ledger;
        if (!ReferenceEquals(_pictures, pictures))
        {
            if (_pictures is not null)
                _pictures.ThumbnailSaved -= OnThumbnailSaved;
            if (pictures is not null)
                pictures.ThumbnailSaved += OnThumbnailSaved;
            _pictures = pictures;
        }

        _configuration = configuration;
        BindHostedProjects(owner);
        BindOthers(configuration is null ? null : owner?.ProjectSync?.Overview);
        Sync();
    }

    // The projects of the linked computers, and what is said about those that they share.
    private void BindOthers(ProjectSyncOverview? overview)
    {
        if (!ReferenceEquals(_overview, overview))
        {
            if (_overview is not null) _overview.Changed -= SyncOthers;
            _overview = overview;
            if (overview is not null) overview.Changed += SyncOthers;
        }

        SyncOthers();
    }

    private void SyncOthers()
    {
        IReadOnlyList<OtherComputer> computers = _overview?.Computers ?? [];
        var before = _others.ToDictionary(other => other.Computer, other => other.Items);
        _others.Clear();
        foreach (OtherComputer computer in computers)
        {
            RemoteProject[] projects = [.. computer.Projects.Where(project => !project.IsMissing).DistinctBy(project => project.Id)];
            if (projects.Length == 0) continue;

            Dictionary<string, RecentProjectItem> known = before.GetValueOrDefault(computer.Key, []).ToDictionary(item => item.Project!.Id);
            var items = new List<RecentProjectItem>();
            foreach (RemoteProject project in projects)
            {
                // A project that has another name now is another row.
                bool isNew = !known.TryGetValue(project.Id, out RecentProjectItem? item) || item.Name != project.Name;
                if (isNew) item = new RecentProjectItem(computer, project, _thumbnailDecodeWidth);
                else known.Remove(project.Id);
                // What could not be had while the computer was away can be had now.
                bool isBack = item!.IsAway.Value && computer.IsOnline;
                if (item.Show(computer, project) || isNew || isBack)
                    _ = item.LoadPictureAsync(_overview!.Others, _remoteThumbnailGate);
                item.Sync.Value = _overview!.IsPreparing(item.OpeningKey) ? ProjectSyncText.Preparing : computer.IsOnline ? ProjectSyncText.Describe(project.AgentState) : null;
                items.Add(item);
            }

            _others.Add((computer.Key, items));
        }

        SyncRows();
        foreach (RecentProjectItem item in before.Values.SelectMany(items => items).Except(_others.SelectMany(other => other.Items))) item.Dispose();
        foreach (RecentProjectItem item in _items) ShowSync(item);
    }

    private void ShowSync(RecentProjectItem item)
    {
        if (item.IsRemoteOnly) return;

        IReadOnlyList<SyncedStatus> statuses = _overview?.GetStatuses(item.FullName, item.CanonicalFile.Value) ?? [];
        item.Sync.Value = _overview?.IsPreparing(item.FullName) == true ? ProjectSyncText.Preparing : ProjectSyncText.Describe(statuses, key => _overview!.GetName(key));
    }

    // Puts the rows into their order with as few changes as possible, so that those that stay do not flicker.
    private void SyncRows()
    {
        List<object> rows = [];
        RecentProjectItem[] own = [.. _items.Where(item => item.UnclonedRepositoryId is null)];
        RecentProjectItem[] cloud = [.. _items.Where(item => item.UnclonedRepositoryId is not null)];
        // With nothing from anywhere else, there is nothing to tell apart.
        if (own.Length > 0 && (cloud.Length > 0 || _others.Count > 0)) rows.Add(ProjectListHeading.Own);
        rows.AddRange(own);
        if (cloud.Length > 0) rows.Add(ProjectListHeading.Cloud);
        rows.AddRange(cloud);
        foreach ((RemotePublicKey key, List<RecentProjectItem> items) in _others)
        {
            if (_overview?.FindComputer(key) is not { } computer) continue;

            rows.Add(ProjectListHeading.Of(computer));
            rows.AddRange(items);
        }

        var kept = rows.ToHashSet();
        for (int i = _rows.Count - 1; i >= 0; i--)
        {
            // A heading that says something else stays where it is.
            if (!kept.Contains(_rows[i]) && !(_rows[i] is ProjectListHeading heading && rows.Exists(row => row is ProjectListHeading other && other.IsSamePlace(heading))))
                _rows.RemoveAt(i);
        }

        for (int i = 0; i < rows.Count; i++)
        {
            if (i < _rows.Count && _rows[i].Equals(rows[i])) continue;

            int current = FindRow(rows[i]);
            if (current < 0) _rows.Insert(i, rows[i]);
            else if (current != i) _rows.Move(current, i);
            if (!_rows[i].Equals(rows[i])) _rows[i] = rows[i];
        }
    }

    private int FindRow(object row)
    {
        for (int i = 0; i < _rows.Count; i++)
        {
            if (_rows[i].Equals(row) || (_rows[i] is ProjectListHeading heading && row is ProjectListHeading other && heading.IsSamePlace(other))) return i;
        }

        return -1;
    }

    // Takes a change to the recent projects, which can also change which of them are clones of hosted repositories.
    public void Refresh()
    {
        Sync();
        RefreshHostedProjects();
    }

    public void Dispose()
    {
        Bind(null, null);
        StopListeningToSharedMediaFolders();
    }

    private void BindHostedProjects(MainViewModel? owner)
    {
        if (ReferenceEquals(_repositoryOwner, owner))
            return;

        _repositoriesSubscription?.Dispose();
        _repositoriesSubscription = null;
        _repositorySource?.Dispose();
        _repositorySource = null;
        if (_repositoryOwner is not null)
            _repositoryOwner.HostedRepositoryDeleted -= OnHostedRepositoryDeleted;
        StopListeningToSharedMediaFolders();
        _repositoryOwner = owner;
        _hostedRepositories = [];
        _localRepositories.Clear();
        _sharedMediaRepositories = new HashSet<Guid>();

        if (owner is null)
        {
            RefreshHostedProjects();
            return;
        }

        if (owner.AppServices.GetService<SharedMediaFolderService>() is { } sharedMediaFolders)
        {
            _sharedMediaFolders = sharedMediaFolders;
            sharedMediaFolders.Changed += OnSharedMediaFoldersChanged;
        }
        owner.HostedRepositoryDeleted += OnHostedRepositoryDeleted;
        var source = new HostedRepositoryPickerViewModel(owner._beutlClients, CancellationToken.None);
        _repositorySource = source;
        _repositoriesSubscription = source.Repositories.Subscribe(_ => RefreshHostedProjects());
        source.SetActive(true);
    }

    private void OnSharedMediaFoldersChanged(object? sender, SharedMediaFoldersChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(RefreshHostedProjects);
    }

    private void StopListeningToSharedMediaFolders()
    {
        if (_sharedMediaFolders is { } sharedMediaFolders)
        {
            sharedMediaFolders.Changed -= OnSharedMediaFoldersChanged;
            _sharedMediaFolders = null;
        }
    }

    private void RefreshHostedProjects()
    {
        _repositoryScan?.Cancel();
        _repositoryScan = null;
        if (_repositoryOwner is not { } owner
            || _repositorySource is not { RepositoryListUser: { } user } source
            || !ReferenceEquals(source.User, user)
            || source.Repositories.Value is not { Count: > 0 } repositories)
        {
            _hostedRepositories = [];
            _localRepositories.Clear();
            _sharedMediaRepositories = new HashSet<Guid>();
            Sync();
            return;
        }

        var scan = new CancellationTokenSource();
        _repositoryScan = scan;
        string[] paths = _configuration?.RecentProjects.Distinct(StringComparer.Ordinal).ToArray() ?? [];
        var locator = new LocalRepositoryLocator(owner.Configuration.VersionControlConfig);
        _ = LoadHostedProjectsAsync(locator, paths, repositories, user, scan);
    }

    private async Task LoadHostedProjectsAsync(
        LocalRepositoryLocator locator, string[] paths, IReadOnlyList<GitRepositorySummary> repositories,
        AuthenticatedUser user, CancellationTokenSource scan)
    {
        try
        {
            Task<Dictionary<string, Guid>> localTask =
                locator.FindProjectRepositoriesAsync(paths, repositories, scan.Token);
            Task<HashSet<Guid>> sharedMediaTask = _sharedMediaFolders is { } sharedMediaFolders
                ? SharedMediaHostedRepositories.FindLocalAsync(sharedMediaFolders.Current, repositories, scan.Token)
                : Task.FromResult(new HashSet<Guid>());
            await Task.WhenAll(localTask, sharedMediaTask);
            if (ReferenceEquals(_repositoryScan, scan) && ReferenceEquals(_repositorySource?.User, user))
                ShowHostedRepositories(repositories, localTask.Result, sharedMediaTask.Result);
        }
        catch (OperationCanceledException) when (scan.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not match hosted repositories to recent projects.");
            if (ReferenceEquals(_repositoryScan, scan) && ReferenceEquals(_repositorySource?.User, user))
                ShowHostedRepositories(repositories, new Dictionary<string, Guid>(StringComparer.Ordinal));
        }
        finally
        {
            if (ReferenceEquals(_repositoryScan, scan))
                _repositoryScan = null;
            scan.Dispose();
        }
    }

    // Lists repositories, with localRepositories naming the recent projects that are clones of them. Tests stand in
    // for the account's repositories here.
    internal void ShowHostedRepositories(IReadOnlyList<GitRepositorySummary> repositories, Dictionary<string, Guid> localRepositories)
        => ShowHostedRepositories(repositories, localRepositories, new HashSet<Guid>());

    internal void ShowHostedRepositories(
        IReadOnlyList<GitRepositorySummary> repositories, Dictionary<string, Guid> localRepositories,
        IReadOnlySet<Guid> sharedMediaRepositories)
    {
        _hostedRepositories = repositories;
        _localRepositories = localRepositories;
        _sharedMediaRepositories = sharedMediaRepositories;
        Sync();
        MarkSharedMediaRepositories();
    }

    private void MarkSharedMediaRepositories()
    {
        var listed = new Dictionary<Guid, GitRepositorySummary>();
        foreach (GitRepositorySummary repository in _hostedRepositories)
        {
            if (Guid.TryParseExact(repository.Id, "D", out Guid id))
                listed.TryAdd(id, repository);
        }

        HostedGitRepositoryService? service = _repositorySource?.Service;
        AuthenticatedUser? user = _repositorySource?.User;
        Func<Guid, Task>? seam = SetRepositoryKindForTesting;
        string accountId = user?.Profile.Id ?? string.Empty;

        foreach (Guid id in _sharedMediaRepositories)
        {
            if (!listed.TryGetValue(id, out GitRepositorySummary? repository)
                || SharedMediaHostedRepositories.IsMedia(repository))
            {
                continue;
            }

            if (seam is null && (service is null || user is null))
                continue;

            lock (s_sharedMediaMarkGate)
            {
                if (!s_sharedMediaMarks.Add((id, accountId)))
                    continue;
            }

            _ = MarkSharedMediaRepositoryAsync(id, seam, service, user);
        }
    }

    private async Task MarkSharedMediaRepositoryAsync(
        Guid repositoryId, Func<Guid, Task>? seam, HostedGitRepositoryService? service, AuthenticatedUser? user)
    {
        try
        {
            Task request = seam is not null
                ? seam(repositoryId)
                : service!.SetKindAsync(repositoryId, GitRepositoryKinds.Media, user!);
            await request.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            s_logger.LogInformation(ex, "Could not mark shared media repository {RepositoryId} as media.", repositoryId);
        }
    }

    // Asks before deleting the hosted repository of item, the one it was cloned from or the one it stands for.
    public async Task DeleteHostedRepositoryAsync(TopLevel owner, RecentProjectItem item, INotificationService notifications)
    {
        if (_deletingHostedRepository
            || _repositorySource is not { RepositoryListUser: { } user } source
            || !ReferenceEquals(source.User, user))
        {
            return;
        }

        Guid repositoryId;
        if (item.UnclonedRepositoryId is { } remoteId)
            repositoryId = remoteId;
        else if (!_localRepositories.TryGetValue(item.FullName, out repositoryId))
            return;

        string id = repositoryId.ToString("D");
        var repository = source.Repositories.Value.FirstOrDefault(repo => string.Equals(repo.Id, id, StringComparison.OrdinalIgnoreCase));
        if (repository is null)
            return;

        _deletingHostedRepository = true;
        try
        {
            bool deleted = false;
            await HostedRepositoryDeletionDialog.ShowAsync(owner, repository.Name, async () =>
            {
                if (!ReferenceEquals(_repositorySource, source))
                    return;

                await source.DeleteAsync(repositoryId, user);
                deleted = true;
            });
            if (deleted)
                PublishHostedRepositoryDeleted(repositoryId);
        }
        catch (OperationCanceledException)
        {
        }
        catch (HostedGitApiException ex)
        {
            notifications.ShowError(Strings.HostedGit_DeleteRepository, ex.Message);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not delete hosted repository {RepositoryId}.", repositoryId);
            notifications.ShowError(Strings.HostedGit_DeleteRepository, Strings.HostedGit_RequestFailed);
        }
        finally
        {
            _deletingHostedRepository = false;
        }
    }

    // Tells the other feeds of the window that repositoryId is gone.
    internal void PublishHostedRepositoryDeleted(Guid repositoryId)
        => _repositoryOwner?.PublishHostedRepositoryDeleted(this, repositoryId);

    private void OnHostedRepositoryDeleted(RecentProjectsFeed sender, Guid repositoryId)
    {
        if (ReferenceEquals(sender, this))
            return;

        // Drops it now and fetches the list again, so a later match against the local clones does not bring it back.
        string id = repositoryId.ToString("D");
        _hostedRepositories = [.. _hostedRepositories.Where(repo => !string.Equals(repo.Id, id, StringComparison.OrdinalIgnoreCase))];
        Sync();
        _ = _repositorySource?.RefreshAsync();
    }

    // Reads the picture of the entry for projectFile again, which ProjectThumbnailService has just renewed.
    private void OnThumbnailSaved(string projectFile)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_configuration is null)
                return;

            foreach (RecentProjectItem item in _items)
            {
                if (!item.IsRemoteOnly && string.Equals(item.FullName, projectFile, StringComparison.Ordinal))
                    _ = item.LoadAsync();
            }
        });
    }

    // Holds what the recent projects list asks for, most recent first unless this list keeps places.
    private void Sync()
    {
        string[] allRecentFiles = _configuration != null
            ? [.. _configuration.RecentProjects.Distinct(StringComparer.Ordinal)]
            : [];
        var clonedIds = new HashSet<Guid>();
        var files = new List<string>();
        for (int i = 0; i < allRecentFiles.Length; i++)
        {
            string path = allRecentFiles[i];
            bool firstCopy = _localRepositories.TryGetValue(path, out Guid id) && clonedIds.Add(id);
            if (i < MaxShownProjects || firstCopy)
                files.Add(path);
        }

        var hosted = new Dictionary<Guid, GitRepositorySummary>();
        foreach (GitRepositorySummary repository in _hostedRepositories.OrderByDescending(repo => repo.UpdatedAt))
        {
            if (Guid.TryParseExact(repository.Id, "D", out Guid id) && id != Guid.Empty
                && !clonedIds.Contains(id)
                && !SharedMediaHostedRepositories.IsMedia(repository)
                && !_sharedMediaRepositories.Contains(id))
            {
                hosted.TryAdd(id, repository);
            }
        }

        var localPaths = files.ToHashSet(StringComparer.Ordinal);
        if (_keepsPlaces && _configuration is { } configuration)
        {
            UpdateOrder(configuration.ProjectListOrder, allRecentFiles);
            files = [.. configuration.ProjectListOrder.Where(localPaths.Contains)];
        }

        for (int i = _items.Count - 1; i >= 0; i--)
        {
            RecentProjectItem item = _items[i];
            bool keep = item.UnclonedRepositoryId is { } id
                ? hosted.TryGetValue(id, out GitRepositorySummary? repo)
                    && item.Name == repo.Name
                    && item.ThumbnailUpdatedAt == repo.ThumbnailUpdatedAt
                : localPaths.Contains(item.FullName);
            if (!keep)
            {
                _items.RemoveAt(i);
                item.Dispose();
            }
        }

        for (int i = 0; i < files.Count; i++)
        {
            string path = files[i];
            int current = IndexOfItem(item => item.FullName == path && !item.IsRemoteOnly);
            if (current < 0)
            {
                var item = _thumbnailDecodeWidth is { } width ? new RecentProjectItem(path, width) : new RecentProjectItem(path);
                ShowSync(item);
                _items.Insert(i, item);
                _ = item.LoadAsync();
            }
            else if (current != i)
            {
                _items.Move(current, i);
            }
            _items[i].IsLocalCopy.Value = _localRepositories.ContainsKey(path);
        }

        int position = files.Count;
        foreach ((Guid id, GitRepositorySummary repository) in hosted)
        {
            int current = IndexOfItem(item => item.UnclonedRepositoryId == id);
            if (current < 0)
            {
                var item = new RecentProjectItem(id, repository.Name, repository.UpdatedAt, repository.ThumbnailUpdatedAt,
                    _thumbnailDecodeWidth);
                _items.Insert(position, item);
                if (repository.ThumbnailUpdatedAt.HasValue
                    && _repositorySource?.Service is { } service
                    && _repositorySource.User is { } user)
                {
                    _ = item.LoadRemoteThumbnailAsync(service, user, _remoteThumbnailGate);
                }
            }
            else if (current != position)
            {
                _items.Move(current, position);
            }
            position++;
        }
    }

    // Puts the projects that are new to order before the others, the most recent first, and takes out those that are no
    // longer recent. The others keep their places.
    private static void UpdateOrder(IListProperty<string> order, string[] recentProjects)
    {
        try
        {
            order.Replace(
            [
                .. recentProjects.Except(order, StringComparer.Ordinal),
                .. order.Intersect(recentProjects, StringComparer.Ordinal),
            ]);
        }
        catch (Exception ex)
        {
            // Every change saves the settings file. When that fails, the order still holds until Beutl exits.
            s_logger.LogWarning(ex, "Failed to save the order of the project list.");
        }
    }

    private int IndexOfItem(Func<RecentProjectItem, bool> match)
    {
        for (int i = 0; i < _items.Count; i++)
        {
            if (match(_items[i]))
                return i;
        }

        return -1;
    }
}
