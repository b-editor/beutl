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
using Beutl.Services;
using Beutl.Views;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels;

// The entries of a recent-projects list, kept in the list it is given: the recent project files, most recent first,
// then the hosted repositories of the signed-in account that no listed project is a clone of. The start screen and
// the project list each keep one, the start screen only while it is shown.
internal sealed class RecentProjectsFeed : IDisposable
{
    // Every picture stays decoded while it is listed, and the recent list has no end, so a list shows the most recent
    // ones only. The File menu still lists them all.
    internal const int MaxShownProjects = 100;

    private static readonly ILogger s_logger = Log.CreateLogger<RecentProjectsFeed>();

    // A hosted repository deleted through one feed, so the others of the same window stop listing it: each feed lists
    // the repositories it fetched itself. Only a feed that lists hosted repositories listens.
    private static event Action<RecentProjectsFeed, MainViewModel, Guid>? HostedRepositoryDeleted;

    private readonly ObservableCollection<RecentProjectItem> _items;
    private readonly int? _thumbnailDecodeWidth;
    private readonly SemaphoreSlim _remoteThumbnailGate = new(4, 4);
    private ViewConfig? _configuration;
    private MainViewModel? _repositoryOwner;
    private HostedRepositoryPickerViewModel? _repositorySource;
    private IDisposable? _repositoriesSubscription;
    private CancellationTokenSource? _repositoryScan;
    private IReadOnlyList<GitRepositorySummary> _hostedRepositories = [];
    private Dictionary<string, Guid> _localRepositories = new(StringComparer.Ordinal);
    private bool _deletingHostedRepository;

    // thumbnailDecodeWidth, when given, is the width the entries hold their pictures at.
    public RecentProjectsFeed(ObservableCollection<RecentProjectItem> items, int? thumbnailDecodeWidth = null)
    {
        _items = items;
        _thumbnailDecodeWidth = thumbnailDecodeWidth;
    }

    // Lists the recent projects of configuration, and the hosted repositories of owner's account. A null
    // configuration lists nothing, and a null owner no hosted repository.
    public void Bind(ViewConfig? configuration, MainViewModel? owner)
    {
        // Only a feed that lists something takes renewed pictures, so the hidden start screen holds none.
        if (_configuration is null && configuration is not null)
            ProjectThumbnailService.Saved += OnThumbnailSaved;
        else if (_configuration is not null && configuration is null)
            ProjectThumbnailService.Saved -= OnThumbnailSaved;

        _configuration = configuration;
        BindHostedProjects(owner);
        Sync();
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
            HostedRepositoryDeleted -= OnHostedRepositoryDeleted;
        _repositoryOwner = owner;
        _hostedRepositories = [];
        _localRepositories.Clear();

        if (owner is null)
        {
            RefreshHostedProjects();
            return;
        }

        HostedRepositoryDeleted += OnHostedRepositoryDeleted;
        var source = new HostedRepositoryPickerViewModel(owner._beutlClients, CancellationToken.None);
        _repositorySource = source;
        _repositoriesSubscription = source.Repositories.Subscribe(_ => RefreshHostedProjects());
        source.SetActive(true);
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
            Dictionary<string, Guid> localRepositories = await locator.FindProjectRepositoriesAsync(paths, repositories, scan.Token);
            if (ReferenceEquals(_repositoryScan, scan) && ReferenceEquals(_repositorySource?.User, user))
                ShowHostedRepositories(repositories, localRepositories);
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
    {
        _hostedRepositories = repositories;
        _localRepositories = localRepositories;
        Sync();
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
            await EditorHostFallback.ShowHostedRepositoryDeletionDialogAsync(owner, repository.Name, async () =>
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
    {
        if (_repositoryOwner is { } owner)
            HostedRepositoryDeleted?.Invoke(this, owner, repositoryId);
    }

    private void OnHostedRepositoryDeleted(RecentProjectsFeed sender, MainViewModel owner, Guid repositoryId)
    {
        if (ReferenceEquals(sender, this) || !ReferenceEquals(owner, _repositoryOwner))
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

    // Holds what the recent projects list asks for, most recent first.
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
            if (Guid.TryParseExact(repository.Id, "D", out Guid id) && id != Guid.Empty && !clonedIds.Contains(id))
                hosted.TryAdd(id, repository);
        }

        var localPaths = files.ToHashSet(StringComparer.Ordinal);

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
                _items.Insert(i, item);
                _ = item.LoadAsync();
            }
            else if (current != i)
            {
                _items.Move(current, i);
            }
            _items[i].RepositoryLabel.Value = _localRepositories.ContainsKey(path) ? Strings.HostedGit_ClonedProject : null;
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
