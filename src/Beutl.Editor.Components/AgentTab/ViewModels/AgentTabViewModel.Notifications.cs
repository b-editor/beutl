using Avalonia.Threading;
using Reactive.Bindings;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal sealed partial class AgentTabViewModel
{
    private readonly HashSet<Guid> _notifiedThreads = [];
    private readonly ReactivePropertySlim<string> _header = new(AgentStrings.Title);
    private Guid? _viewedThread;

    // The views of the tab whose window is the one in use. A tab that moves to another window has two views for a moment.
    // Null until a view shows the tab: a tab that never had one, as in a test, counts as shown.
    private HashSet<object>? _viewsInUse;

    public bool HasBackgroundThreadActivity =>
        _threadRows.Any(row => !row.IsSelected && (row.NeedsAttention || row.IsUnread));

    // Whether the user can be looking at the tab. A selected tab stays selected while the user is in another window or
    // another app, and while its editor is not the one shown.
    private bool IsInSight => IsSelected.Value && _viewsInUse is not { Count: 0 };

    internal void SetViewInUse(object view, bool inUse)
    {
        if (_disposed)
            return;
        bool wasInSight = IsInSight;
        _viewsInUse ??= [];
        if (inUse)
            _viewsInUse.Add(view);
        else
            _viewsInUse.Remove(view);
        if (IsInSight != wasInSight)
            UpdateSight();
    }

    private void OnTabSelectionChanged(bool selected)
    {
        if (Dispatcher.UIThread.CheckAccess())
            UpdateSight();
        else
            Post(UpdateSight);
    }

    private void UpdateSight()
    {
        UpdateThreadViewer();
        if (!IsInSight)
            return;

        _notifiedThreads.Clear();
        _header.Value = AgentStrings.Title;
        // Coming back to the window happens often, and a thread with nothing new needs no write.
        if (_viewedThread is { } threadId && _selectedThread is not { IsUnread: false })
            _ = _sessions.MarkReadAsync(_host.Runtime, threadId, _lifetime.Token);
    }

    private void UpdateThreadViewer()
    {
        Guid? next = !_disposed && IsInSight ? _controller?.ThreadId : null;
        if (_viewedThread == next)
            return;

        if (_viewedThread is { } previous)
            _sessions.DetachViewer(previous);
        _viewedThread = next;
        if (next is { } id)
            _sessions.AttachViewer(id);
    }

    private void OnActivityNotified(Guid threadId)
    {
        if (!IsInSight)
        {
            _notifiedThreads.Add(threadId);
            UpdateNotificationHeader();
        }
    }

    private void UpdateNotificationHeader()
    {
        if (_notifiedThreads.Count == 0 || IsInSight)
            _header.Value = AgentStrings.Title;
        else
        {
            bool needsAttention = _notifiedThreads.Any(id => _sessions.Find(id)?.NeedsAttention == true);
            _header.Value = string.Format(
                CultureInfo.CurrentCulture,
                needsAttention ? AgentStrings.AttentionTabHeader : AgentStrings.UnreadTabHeader,
                AgentStrings.Title
            );
        }
    }
}
