using System.Diagnostics.CodeAnalysis;
using Beutl.Editor.VersionControl;
using Beutl.Editor.VersionControl.Changes;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

// A selected version's changes as edits: the changes it recorded, or its difference from the working tree. The mode
// stays while the tab lives. A version's own changes never change, so the last few are kept by commit; its difference
// from now is computed again on each status notification while the tab is in front, as the changes since the last
// version are.
internal partial class VersionControlTabViewModel
{
    private const int CommitChangesCacheSize = 8;

    private readonly List<CachedCommitChanges> _commitChangesCache = [];
    private VersionChangeWorkingTreeSource _commitTreeSource = new();
    private CancellationTokenSource? _commitChangesCancellation;
    private int _commitChangesRevision;
    private bool _commitChangesStale;
    // The version and the mode the list holds changes for. They stay while no version is selected, so the version
    // selected again, as when a save reloads the history, keeps its rows.
    private string? _commitChangesSha;
    private VersionCommitChangesMode _commitChangesMode;

    public ReactivePropertySlim<VersionCommitChangesMode> CommitChangesMode { get; private set; }

    public VersionChangeListViewModel CommitChanges { get; private set; }

    // The checked-out version's difference from now is the changes since the last version.
    public ReactivePropertySlim<bool> IsHeadCommitNoteVisible { get; private set; }

    // Test seam: the latest computation of the selected version's changes, which tests await.
    internal Task CommitChangesComputation { get; private set; } = Task.CompletedTask;

    // Test seam: reads the working tree's side of the difference from now.
    internal VersionChangeWorkingTreeSource CommitTreeSource => _commitTreeSource;

    [MemberNotNull(nameof(CommitChangesMode), nameof(CommitChanges), nameof(IsHeadCommitNoteVisible))]
    private void InitializeCommitChanges()
    {
        CommitChangesMode = new ReactivePropertySlim<VersionCommitChangesMode>()
            .DisposeWith(_disposables);
        CommitChanges = new VersionChangeListViewModel(LocateChange, LoadChangeDiffAsync)
            .DisposeWith(_disposables);
        IsHeadCommitNoteVisible = new ReactivePropertySlim<bool>()
            .DisposeWith(_disposables);
        CommitChangesMode
            .Skip(1)
            .Subscribe(_ => OnCommitChangesModeChanged())
            .DisposeWith(_disposables);
        SelectedCommit
            .Subscribe(_ => UpdateHeadCommitNote())
            .DisposeWith(_disposables);
        IsSelected
            .Subscribe(OnCommitChangesVisibilityChanged)
            .DisposeWith(_disposables);
    }

    // As a version is selected, before its files are read: another version, or another mode, empties the list at once.
    private void SelectCommitChanges(VersionControlCommitViewModel? commit)
    {
        if (commit is null)
        {
            DeselectCommitChanges();
            return;
        }

        if (!string.Equals(commit.Commit.Sha, _commitChangesSha, StringComparison.Ordinal)
            || _commitChangesMode != CommitChangesMode.Value)
        {
            CancelCommitChanges();
            CommitChanges.Clear();
            _commitChangesSha = commit.Commit.Sha;
            _commitChangesMode = CommitChangesMode.Value;
            _commitChangesStale = false;
        }
    }

    // Once the selected version's files are read, which the list falls back to. A version shown again keeps its rows:
    // its own changes come again from the cache, which also reads open line diffs again, and its difference from now is
    // computed again only when a notification left it out of date. A computation under way is the latest already.
    private void ShowSelectedCommitChanges()
    {
        if (_commitChangesSha is null || SelectedCommit.Value is null || _commitChangesCancellation is not null)
        {
            return;
        }

        bool visible = IsSelected.Value && !HasBlockingGuidance.Value;
        if (CommitChanges.Content is null
            || (visible && (_commitChangesStale || _commitChangesMode == VersionCommitChangesMode.InThisVersion)))
        {
            RefreshCommitChanges();
        }
    }

    // The list is hidden while no version is selected. What it holds stays for the same version selected again, and a
    // difference from now is read again then.
    private void DeselectCommitChanges()
    {
        if (_commitChangesCancellation is not null || _commitChangesMode == VersionCommitChangesMode.FromNow)
        {
            _commitChangesStale = true;
        }

        CancelCommitChanges();
    }

    private void OnCommitChangesModeChanged()
    {
        UpdateHeadCommitNote();
        if (_commitChangesSha is null || SelectedCommit.Value is null)
        {
            return;
        }

        CancelCommitChanges();
        CommitChanges.Clear();
        _commitChangesMode = CommitChangesMode.Value;
        RefreshCommitChanges();
    }

    private void OnCommitChangesVisibilityChanged(bool visible)
    {
        if (visible)
        {
            if (_commitChangesStale && SelectedCommit.Value is not null && !HasBlockingGuidance.Value)
            {
                RefreshCommitChanges();
            }
        }
        else if (_commitChangesCancellation is not null)
        {
            // A computation for a tab behind another is left for when the tab comes back.
            CancelCommitChanges();
            _commitChangesStale = true;
        }
    }

    // Called for every status the tab applies: the working tree, and HEAD, may have moved.
    private void UpdateCommitChanges()
    {
        UpdateHeadCommitNote();
        if (_commitChangesSha is null || _commitChangesMode != VersionCommitChangesMode.FromNow)
        {
            return;
        }

        _commitChangesStale = true;
        if (SelectedCommit.Value is not null && IsSelected.Value && !HasBlockingGuidance.Value)
        {
            RefreshCommitChanges();
        }
    }

    private void UpdateHeadCommitNote()
    {
        IsHeadCommitNoteVisible.Value = CommitChangesMode.Value == VersionCommitChangesMode.FromNow
                                        && SelectedCommit.Value is { } commit
                                        && string.Equals(commit.Commit.Sha, _lastStatusHead, StringComparison.Ordinal);
    }

    private void ResetCommitChanges()
    {
        CancelCommitChanges();
        CommitChanges.Clear();
        _commitChangesSha = null;
        _commitChangesStale = false;
        _commitChangesCache.Clear();
        // The files read belong to the previous repository.
        _commitTreeSource = new VersionChangeWorkingTreeSource { ReadFile = _commitTreeSource.ReadFile };
    }

    private void RefreshCommitChanges()
    {
        if (_disposed
            || _commitChangesSha is not { } sha
            || _service is not { Repository: { } repository } service
            || _serviceBindingCancellation is null)
        {
            return;
        }

        _commitChangesStale = false;
        CancelCommitChanges();
        VersionCommitChangesMode mode = _commitChangesMode;
        ProjectChangeContext context = CreateChangeContext(repository);
        if (mode == VersionCommitChangesMode.InThisVersion && FindCachedCommitChanges(sha, context) is { } cached)
        {
            CommitChanges.Show(cached, CreateRowFormatter());
            return;
        }

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_serviceBindingCancellation.Token);
        _commitChangesCancellation = cancellation;
        int revision = ++_commitChangesRevision;
        CommitChanges.IsComputing.Value = true;
        CommitChangesComputation = ComputeCommitChangesAsync(
            service, repository, sha, mode, context, revision, cancellation);
    }

    private void CancelCommitChanges()
    {
        _commitChangesRevision++;
        CancellationTokenSource? cancellation = _commitChangesCancellation;
        _commitChangesCancellation = null;
        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        CommitChanges.IsComputing.Value = false;
    }

    // A computation that a newer one superseded is canceled, and its result is dropped if it finishes anyway.
    private async Task ComputeCommitChangesAsync(
        IProjectVersionControlService service,
        RepositoryInfo repository,
        string sha,
        VersionCommitChangesMode mode,
        ProjectChangeContext context,
        int revision,
        CancellationTokenSource cancellation)
    {
        CancellationToken cancellationToken = cancellation.Token;
        try
        {
            VersionChangeListContent content;
            try
            {
                content = mode == VersionCommitChangesMode.InThisVersion
                    ? await ComputeOwnChangesAsync(service, sha, context, cancellationToken)
                    : await ComputeChangesFromNowAsync(service, repository, sha, context, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to list the changes of a version.");
                content = VersionChangeWorkingTreeSource.ListFilesOnly(
                    [],
                    mode == VersionCommitChangesMode.InThisVersion
                        ? new ProjectRevision.ParentOf(sha)
                        : new ProjectRevision.Commit(sha));
            }

            if (_disposed || revision != _commitChangesRevision || !ReferenceEquals(service, _service))
            {
                return;
            }

            if (mode == VersionCommitChangesMode.InThisVersion && !content.IsFileListOnly)
            {
                CacheCommitChanges(sha, context, content);
            }

            CommitChanges.Show(content, CreateRowFormatter());
            CommitChanges.IsComputing.Value = false;
        }
        finally
        {
            if (ReferenceEquals(_commitChangesCancellation, cancellation))
            {
                _commitChangesCancellation = null;
            }

            cancellation.Dispose();
        }
    }

    private async Task<VersionChangeListContent> ComputeOwnChangesAsync(
        IProjectVersionControlService service,
        string sha,
        ProjectChangeContext context,
        CancellationToken cancellationToken)
    {
        if (service is IProjectRevisionReader reader)
        {
            try
            {
                return await VersionChangeCommitSource.ComputeAsync(reader, sha, context, cancellationToken);
            }
            catch (Exception ex)
                when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Failed to list the files a version changed.");
            }
        }

        // Without its changes, the version's files are listed alone, as the history has read them.
        IReadOnlyList<FileChange> files = _fileCache.TryGet(sha, out IReadOnlyList<FileChange> cached)
            ? cached
            : await service.GetCommitFilesAsync(sha, cancellationToken);
        return VersionChangeWorkingTreeSource.ListFilesOnly(files, new ProjectRevision.ParentOf(sha));
    }

    // Nothing but the reader lists the files that differ from the working tree, so without it no file is listed.
    private Task<VersionChangeListContent> ComputeChangesFromNowAsync(
        IProjectVersionControlService service,
        RepositoryInfo repository,
        string sha,
        ProjectChangeContext context,
        CancellationToken cancellationToken)
        => service is IProjectRevisionReader reader
            ? _commitTreeSource.ComputeAsync(reader, repository.RepoRoot, sha, context, [], cancellationToken)
            : Task.FromResult(VersionChangeWorkingTreeSource.ListFilesOnly([], new ProjectRevision.Commit(sha)));

    // The scenes the changes were grouped under are part of the result, so a cached one is used only for the same.
    private VersionChangeListContent? FindCachedCommitChanges(string sha, ProjectChangeContext context)
    {
        int index = _commitChangesCache.FindIndex(entry => string.Equals(entry.Sha, sha, StringComparison.Ordinal));
        if (index < 0 || !_commitChangesCache[index].Context.Scenes.SequenceEqual(context.Scenes))
        {
            return null;
        }

        CachedCommitChanges entry = _commitChangesCache[index];
        _commitChangesCache.RemoveAt(index);
        _commitChangesCache.Insert(0, entry);
        return entry.Content;
    }

    private void CacheCommitChanges(string sha, ProjectChangeContext context, VersionChangeListContent content)
    {
        _commitChangesCache.RemoveAll(entry => string.Equals(entry.Sha, sha, StringComparison.Ordinal));
        _commitChangesCache.Insert(0, new CachedCommitChanges(sha, context, content));
        if (_commitChangesCache.Count > CommitChangesCacheSize)
        {
            _commitChangesCache.RemoveAt(_commitChangesCache.Count - 1);
        }
    }

    private sealed record CachedCommitChanges(
        string Sha,
        ProjectChangeContext Context,
        VersionChangeListContent Content);
}
