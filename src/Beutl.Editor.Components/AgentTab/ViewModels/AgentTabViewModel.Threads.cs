using Beutl.Agents;
using Beutl.Controls.PropertyEditors;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel
{
    private AgentThreadRow[] _threadRows = [];
    private Guid? _deletedSelection;
    private CancellationTokenSource? _threadSearchCancellation;
    private IReadOnlyDictionary<Guid, string> _threadSnippets = new Dictionary<Guid, string>();

    public string? ThreadSearch
    {
        get;
        set
        {
            if (Set(ref field, value))
                StartThreadBodySearch(reset: true);
        }
    }

    public bool ShowArchived
    {
        get;
        set
        {
            if (Set(ref field, value))
                StartThreadBodySearch(reset: true);
        }
    }

    public IReadOnlyList<AgentThreadRow> FilteredThreads { get; private set => Set(ref field, value); } = [];
    public IReadOnlyList<AgentThreadRow> RecentThreads { get; private set => Set(ref field, value); } = [];

    public string ThreadPinLabel => _selectedThread?.IsPinned == true ? AgentStrings.UnpinThread : AgentStrings.PinThread;
    public string ThreadArchiveLabel => _selectedThread?.IsArchived == true ? AgentStrings.UnarchiveThread : AgentStrings.ArchiveThread;

    internal Task SetPinnedAsync(AgentThreadMetadata thread)
        => ManageAsync(async ct => ReplaceThread(await _host.Runtime.SetPinnedAsync(_projectPath, thread.Id, !thread.IsPinned, ct)));

    internal Task SetArchivedAsync(AgentThreadMetadata thread)
        => ManageAsync(async ct => ReplaceThread(await _host.Runtime.SetArchivedAsync(_projectPath, thread.Id, !thread.IsArchived, ct)));

    public Task ToggleCurrentPinAsync() => _selectedThread is { } thread ? SetPinnedAsync(thread) : Task.CompletedTask;
    public Task ToggleCurrentArchiveAsync() => _selectedThread is { } thread ? SetArchivedAsync(thread) : Task.CompletedTask;

    public bool IsRegeneratingTitle => _selectedThread is { } thread && _sessions.IsNaming(thread.Id);
    public bool CanRegenerateTitle => CanManageSelected && !IsRegeneratingTitle && SelectedProvider?.IsAvailable == true;

    // A model takes its time, so the tab can be used meanwhile.
    public async Task RegenerateTitleAsync()
    {
        if (!CanRegenerateTitle || _selectedThread is not { } thread || SelectedProvider is not { } provider)
            return;
        SetError(null);
        try
        {
            await _sessions.RegenerateTitleAsync(_host.Runtime, thread.Id, provider.Descriptor);
        }
        catch (OperationCanceledException) when (_sessions.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not regenerate the title of an agent thread.");
            if (!_disposed && _selectedThread?.Id == thread.Id)
                SetError(ex.Message, AgentStrings.TitleNotRegenerated);
        }
    }

    public Task ForkThreadAsync() => ManageAsync(async ct =>
    {
        if (_controller is { } controller && _selectedThread is { } source
            && await controller.ForkThreadAsync(null, AgentThreadTitleGenerator.ForkTitle(source.Title), true, ct) is { } fork)
            await LoadThreadAsync(fork, ct);
    });

    private void UpdateThreadRows()
    {
        var previous = _threadRows.ToDictionary(row => row.Thread.Id);
        _threadRows = _threads.OrderByDescending(thread => thread.IsPinned).ThenByDescending(thread => thread.UpdatedAt).Select(thread =>
        {
            string provider = ProviderDisplayName(thread.ProviderId);
            bool isSelected = _selectedThread?.Id == thread.Id;
            var row = previous.GetValueOrDefault(thread.Id) ?? new AgentThreadRow(thread, provider, isSelected);
            row.UpdateThread(thread, provider, isSelected);
            row.UpdateState(_sessions.Find(thread.Id));
            return row;
        }).ToArray();
        UpdateMarkColors();
        var recent = _threadRows.Where(row => !row.Thread.IsArchived).Take(3).ToArray();
        if (!RecentThreads.SequenceEqual(recent))
            RecentThreads = recent;
        FilterThreadRows();
        Notify(nameof(HasBackgroundThreadActivity), nameof(ThreadPickerTooltip));
    }

    private void UpdateMarkColors()
    {
        foreach (AgentThreadRow row in _threadRows)
        {
            Avalonia.Media.Color? color = _editMarks?.FindColor(row.Thread.Id);
            if ((row.MarkBrush as Avalonia.Media.ISolidColorBrush)?.Color != color)
                row.MarkBrush = color is { } found ? new Avalonia.Media.Immutable.ImmutableSolidColorBrush(found) : null;
        }
    }

    private string ProviderDisplayName(string id)
        => _detectedProviders.FirstOrDefault(provider => provider.Descriptor.Id == id)?.Name ?? id;

    private void FilterThreadRows()
    {
        string? term = ThreadSearch?.Trim();
        SearchWords words = SearchWords.Parse(term);
        var rows = _threadRows.Where(row => ShowArchived || !row.Thread.IsArchived);
        var filtered = rows.Where(row =>
        {
            _threadSnippets.TryGetValue(row.Thread.Id, out string? snippet);
            row.MatchSnippet = snippet;
            return string.IsNullOrEmpty(term) || snippet is not null
                || words.Match(row.Thread.Title, row.ProviderName, row.Thread.ProviderId);
        }).ToArray();
        if (!FilteredThreads.SequenceEqual(filtered))
            FilteredThreads = filtered;
    }

    private void StartThreadBodySearch(bool reset = false)
    {
        CancelThreadBodySearch();
        if (reset)
        {
            _threadSnippets = new Dictionary<Guid, string>();
            FilterThreadRows();
        }
        if (!_disposed && ThreadSearch?.Trim() is { Length: > 0 } query)
        {
            var cancellation = _threadSearchCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, _sessions.Lifetime);
            _sessions.TrackMetadataWork(SearchThreadBodiesAsync(query, ShowArchived, cancellation));
        }
    }

    internal void CancelThreadBodySearch()
    {
        _threadSearchCancellation?.Cancel();
        _threadSearchCancellation = null;
    }

    private async Task SearchThreadBodiesAsync(string query, bool includeArchived, CancellationTokenSource cancellation)
    {
        var ct = cancellation.Token;
        try
        {
            await Task.Delay(120, ct);
            var results = await _host.Runtime.SearchThreadsAsync(_projectPath, query, includeArchived, ct);
            if (!ct.IsCancellationRequested)
            {
                _threadSnippets = results.ToDictionary(hit => hit.Thread.Id, hit => hit.MatchSnippet);
                FilterThreadRows();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not search agent thread messages.");
        }
        finally
        {
            if (_threadSearchCancellation == cancellation)
                _threadSearchCancellation = null;
            cancellation.Dispose();
        }
    }

    private void OnThreadStateChanged(Guid threadId)
    {
        _threadRows.FirstOrDefault(row => row.Thread.Id == threadId)?.UpdateState(_sessions.Find(threadId));
        Notify(nameof(HasBackgroundThreadActivity), nameof(ThreadPickerTooltip), nameof(IsRegeneratingTitle), nameof(CanRegenerateTitle));
        UpdateNotificationHeader();
    }

    private void OnThreadActivityChanged(Guid threadId, DateTimeOffset? activity, DateTimeOffset? read)
    {
        if (_disposed)
            return;
        int index = FindThreadIndex(threadId);
        if (index < 0)
            return;

        var current = _threads[index];
        var updated = MergeActivity(current, activity, read);
        if (updated == current)
            return;
        _threads[index] = updated;
        if (_selectedThread?.Id == threadId)
        {
            _selectedThread = updated;
            Notify(nameof(SelectedThread));
        }
        UpdateThreadRows();
        if (updated.LastActivityAt != current.LastActivityAt)
            StartThreadBodySearch();
    }

    private static AgentThreadMetadata MergeActivity(AgentThreadMetadata thread, DateTimeOffset? activity, DateTimeOffset? read)
        => thread with
        {
            LastActivityAt = thread.LastActivityAt is null || activity > thread.LastActivityAt ? activity : thread.LastActivityAt,
            LastReadAt = thread.LastReadAt is null || read > thread.LastReadAt ? read : thread.LastReadAt,
            UpdatedAt = activity is { } timestamp && timestamp > thread.UpdatedAt ? timestamp : thread.UpdatedAt
        };

    private int FindThreadIndex(Guid threadId)
    {
        for (int index = 0; index < _threads.Count; index++)
            if (_threads[index].Id == threadId)
                return index;
        return -1;
    }

    private void OnThreadMetadataChanged(Guid threadId, AgentThreadMetadata? metadata)
    {
        if (_disposed)
            return;
        int index = FindThreadIndex(threadId);
        if (metadata is not null)
        {
            if (index < 0)
                _threads.Insert(0, metadata);
            else
            {
                var current = _threads[index];
                metadata = MergeActivity(metadata, current.LastActivityAt, current.LastReadAt);
                _threads[index] = metadata;
            }
            if (_selectedThread?.Id == threadId)
                ApplyThread(metadata, preserveDraft: true);
            UpdateThreadRows();
            if (index < 0)
                StartThreadBodySearch();
            return;
        }

        if (index >= 0)
            _threads.RemoveAt(index);
        if (_notifiedThreads.Remove(threadId))
            UpdateNotificationHeader();
        UpdateThreadRows();
        if (_selectedThread?.Id == threadId)
        {
            _draftTimer.Stop();
            _draftLoaded = _draftDirty = false;
            _deletedSelection = threadId;
            if (CanManage)
                _ = ManageAsync(ct => LoadThreadAsync(RecentThreads.FirstOrDefault()?.Thread, ct));
        }
    }
}

internal sealed class AgentThreadRow(AgentThreadMetadata thread, string providerName, bool selected) : AgentBindable
{
    public AgentThreadMetadata Thread { get; private set => Set(ref field, value); } = thread;
    public string ProviderName { get; private set => Set(ref field, value); } = providerName;
    public bool IsSelected { get; private set => Set(ref field, value); } = selected;
    public string PinLabel => Thread.IsPinned ? AgentStrings.UnpinThread : AgentStrings.PinThread;
    public string ArchiveLabel => Thread.IsArchived ? AgentStrings.UnarchiveThread : AgentStrings.ArchiveThread;
    public bool IsUnread => !IsSelected && Thread.IsUnread;
    public string? MatchSnippet { get; set => Set(ref field, value); }
    public string UpdatedAt => Thread.UpdatedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
    public bool IsRunning { get; private set => Set(ref field, value); }
    public bool NeedsAttention { get; private set => Set(ref field, value); }
    public bool ShowsRunningIndicator { get; private set => Set(ref field, value); }
    public bool CanDelete { get; private set => Set(ref field, value); } = true;

    // The color of the marks that the agent of the thread leaves on what it changes, or null while there are none.
    public Avalonia.Media.IBrush? MarkBrush
    {
        get;
        internal set
        {
            Set(ref field, value);
            Notify(nameof(ShowsMark));
        }
    }

    public bool ShowsMark => ShowsRunningIndicator && MarkBrush is not null;

    internal void UpdateThread(AgentThreadMetadata metadata, string provider, bool isSelected)
    {
        bool threadChanged = Thread != metadata;
        bool selectionChanged = IsSelected != isSelected;
        Thread = metadata;
        ProviderName = provider;
        IsSelected = isSelected;
        if (threadChanged)
            Notify(nameof(PinLabel), nameof(ArchiveLabel), nameof(UpdatedAt));
        if (threadChanged || selectionChanged)
            Notify(nameof(IsUnread));
    }

    internal void UpdateState(AgentThreadController? controller)
    {
        IsRunning = controller?.IsRunning == true;
        NeedsAttention = controller?.NeedsAttention == true;
        ShowsRunningIndicator = IsRunning && !NeedsAttention;
        Notify(nameof(ShowsMark));
        CanDelete = controller?.CanConfigure ?? true;
    }
}
