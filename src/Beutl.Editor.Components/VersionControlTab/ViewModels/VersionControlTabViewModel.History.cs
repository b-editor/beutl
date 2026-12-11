using Beutl.Editor.VersionControl;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

internal partial class VersionControlTabViewModel
{
    public async Task LoadMoreAsync()
    {
        IProjectVersionControlService? service = _service;
        if (service?.Repository is null || !HasMoreHistory.Value)
        {
            return;
        }

        CancellationToken cancellationToken = _serviceBindingCancellation!.Token;
        try
        {
            await _historyGate.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await LoadNextPageCoreAsync(service, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            _historyGate.Release();
        }
    }

    // The change list reads the version in the background, so selecting one finishes at once.
    public Task SelectCommitAsync(VersionControlCommitViewModel? commit)
    {
        SelectedCommit.Value = commit;
        if (commit is not null)
        {
            SelectedWorkingChangesRow.Value = null;
        }
        else if (SelectedWorkingChangesRow.Value is null)
        {
            // A version deselected for the changes since the last one keeps their list open.
            _showingDetail.Value = false;
        }

        SelectCommitChanges(commit);
        return Task.CompletedTask;
    }

    internal Task OpenCommitDetailAsync(VersionControlCommitViewModel commit)
    {
        _showingDetail.Value = true;
        return SelectCommitAsync(commit);
    }

    internal void ShowSelectedCommitDetail()
    {
        if (SelectedCommit.Value is not null)
        {
            _showingDetail.Value = true;
        }
    }

    private void ShowHistory()
    {
        _showingDetail.Value = false;
    }

    private async Task RefreshHistoryAsync(
        IProjectVersionControlService service,
        string? branch,
        int statusRefreshRevision,
        CancellationToken cancellationToken)
    {
        if (service.Repository is null)
        {
            return;
        }

        await _historyGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsCurrentStatusRefresh(
                    service,
                    statusRefreshRevision,
                    cancellationToken))
            {
                return;
            }

            await ReloadHistoryCoreAsync(
                service,
                branch,
                statusRefreshRevision,
                cancellationToken);
        }
        finally
        {
            _historyGate.Release();
        }
    }

    private async Task RefreshHistoryIfChangedAsync(
        IProjectVersionControlService service,
        string? branch,
        int statusRefreshRevision,
        CancellationToken cancellationToken)
    {
        await _historyGate.WaitAsync(cancellationToken);
        try
        {
            if (!IsCurrentStatusRefresh(
                    service,
                    statusRefreshRevision,
                    cancellationToken))
            {
                return;
            }

            IReadOnlyList<CommitInfo> tip = await service.GetHistoryAsync(
                0,
                1,
                cancellationToken);
            if (!IsCurrentStatusRefresh(
                    service,
                    statusRefreshRevision,
                    cancellationToken))
            {
                return;
            }

            var identity = new HistoryIdentity(branch, tip.FirstOrDefault()?.Sha);
            if (_historyIdentity == identity)
            {
                HasMoreHistory.Value = _hasMoreHistory;
                UpdateHistoryStatusMessage();
                return;
            }

            await ReloadHistoryCoreAsync(
                service,
                branch,
                statusRefreshRevision,
                cancellationToken);
        }
        finally
        {
            _historyGate.Release();
        }
    }

    private async Task ReloadHistoryCoreAsync(
        IProjectVersionControlService service,
        string? branch,
        int statusRefreshRevision,
        CancellationToken cancellationToken)
    {
        IsLoading.Value = true;
        try
        {
            IReadOnlyList<CommitInfo> page = await service.GetHistoryAsync(
                0,
                HistoryPageSize,
                cancellationToken);
            if (!IsCurrentStatusRefresh(
                    service,
                    statusRefreshRevision,
                    cancellationToken))
            {
                return;
            }

            string? selectedSha = SelectedCommit.Value?.Commit.Sha;
            _historyIdentity = null;
            DisposeAndClearHistoryItems();
            SelectedCommit.Value = null;
            foreach (CommitInfo commit in page)
            {
                Commits.Add(new VersionControlCommitViewModel(
                    this,
                    commit,
                    _relativeTimeFormatter));
            }

            _nextHistoryOffset = page.Count;
            _hasMoreHistory = page.Count == HistoryPageSize;
            HasMoreHistory.Value = _hasMoreHistory;
            UpdateHistoryStatusMessage();
            _historyIdentity = new HistoryIdentity(
                branch,
                page.FirstOrDefault()?.Sha);
            RebindCombineBoundary();

            if (selectedSha is not null)
            {
                VersionControlCommitViewModel? restoredCommit = Commits.FirstOrDefault(
                    item => string.Equals(
                        item.Commit.Sha,
                        selectedSha,
                        StringComparison.Ordinal));
                if (restoredCommit is null)
                {
                    _showingDetail.Value = false;
                    SelectCommitChanges(null);
                }
                else
                {
                    await SelectCommitAsync(restoredCommit);
                }
            }
            else if (SelectedWorkingChangesRow.Value is null)
            {
                _showingDetail.Value = false;
            }
        }
        finally
        {
            IsLoading.Value = false;
        }
    }

    private async Task LoadNextPageCoreAsync(
        IProjectVersionControlService service,
        CancellationToken cancellationToken)
    {
        if (!ReferenceEquals(service, _service))
        {
            return;
        }

        IsLoading.Value = true;
        try
        {
            IReadOnlyList<CommitInfo> page = await service.GetHistoryAsync(
                _nextHistoryOffset,
                HistoryPageSize,
                cancellationToken);
            if (cancellationToken.IsCancellationRequested
                || !ReferenceEquals(service, _service))
            {
                return;
            }

            foreach (CommitInfo commit in page)
            {
                Commits.Add(new VersionControlCommitViewModel(
                    this,
                    commit,
                    _relativeTimeFormatter));
            }

            _nextHistoryOffset += page.Count;
            _hasMoreHistory = page.Count == HistoryPageSize;
            HasMoreHistory.Value = _hasMoreHistory;
            UpdateHistoryStatusMessage();
            UpdateCombineRows();
        }
        finally
        {
            IsLoading.Value = false;
        }
    }

    private void DisposeAndClearHistoryItems()
    {
        foreach (VersionControlCommitViewModel commit in Commits)
        {
            commit.Dispose();
        }

        Commits.Clear();
    }

    private void UpdateHistoryStatusMessage()
    {
        IsHistoryEmpty.Value = Commits.Count == 0;
        StatusMessage.Value = Commits.Count == 0
            ? Strings.VersionControl_HistoryEmptyHint
            : string.Empty;
    }

    private readonly record struct HistoryIdentity(string? Branch, string? TipSha);
}
