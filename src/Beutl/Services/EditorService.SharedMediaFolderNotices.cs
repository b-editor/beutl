using System.Runtime.CompilerServices;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Services;

public sealed partial class EditorService
{
    private sealed class SharedMediaFolderNoticeEntry(string name, CancellationTokenSource cancellation)
    {
        public string Name { get; } = name;

        public CancellationTokenSource Cancellation { get; } = cancellation;

        // The project or scene editor that asked for the notice: a project's scenes share one notice and it closes
        // once the project is unloaded.
        public HashSet<object> Owners { get; } = new(ReferenceEqualityComparer.Instance);
    }

    private sealed class SharedMediaFolderNoticeOwnerComparer : IEqualityComparer<(object Owner, string Name)>
    {
        public static readonly SharedMediaFolderNoticeOwnerComparer Instance = new();

        public bool Equals((object Owner, string Name) x, (object Owner, string Name) y)
            => ReferenceEquals(x.Owner, y.Owner) && string.Equals(x.Name, y.Name, StringComparison.Ordinal);

        public int GetHashCode((object Owner, string Name) obj)
            => HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Owner), StringComparer.Ordinal.GetHashCode(obj.Name));
    }

    private readonly Dictionary<string, SharedMediaFolderNoticeEntry> _sharedMediaFolderNotices = new(StringComparer.Ordinal);
    private readonly HashSet<(object Owner, string Name)> _dismissedSharedMediaFolderNotices = new(SharedMediaFolderNoticeOwnerComparer.Instance);
    private readonly HashSet<(object Owner, string Name)> _notifiedSharedMediaFolderRemoteMismatches = new(SharedMediaFolderNoticeOwnerComparer.Instance);

    // True the first time a project is told that this computer's remote differs from the one the project lists.
    internal bool TryClaimSharedMediaFolderRemoteMismatch(Project project, string name)
        => _notifiedSharedMediaFolderRemoteMismatches.Add((project, name));

    // Opens the window's notice for name, at most one for each folder name, unless owner has closed it by hand. True
    // when the caller shows the notification, with token as its cancellation token.
    internal bool TryOpenSharedMediaFolderNotice(string name, object owner, out CancellationToken token)
    {
        token = default;
        if (_dismissedSharedMediaFolderNotices.Contains((owner, name)))
            return false;
        if (_sharedMediaFolderNotices.TryGetValue(name, out SharedMediaFolderNoticeEntry? existing))
        {
            existing.Owners.Add(owner);
            return false;
        }

        var cancellation = new CancellationTokenSource();
        var entry = new SharedMediaFolderNoticeEntry(name, cancellation);
        entry.Owners.Add(owner);
        _sharedMediaFolderNotices[name] = entry;
        token = cancellation.Token;
        return true;
    }

    // The user closed the notice by hand: it stays closed for that folder until its owner is opened again.
    internal void CloseSharedMediaFolderNoticeByUser(string name, object owner)
    {
        _dismissedSharedMediaFolderNotices.Add((owner, name));
        if (_sharedMediaFolderNotices.TryGetValue(name, out SharedMediaFolderNoticeEntry? entry))
            RemoveSharedMediaFolderNotice(entry);
    }

    // Media files and their folders are moved outside Beutl, and nothing tells it.
    internal void CheckMediaOfOpenScenes()
    {
        foreach (EditViewModel editor in TabItems.Select(item => item.Context.Value).OfType<EditViewModel>().ToArray())
            editor.NotifyMissingMedia();
    }

    // A check finds the folder present now, so its notice goes away by itself.
    internal void ClosePresentSharedMediaFolderNotices() => ClosePresentSharedMediaFolderNotices(Directory.Exists);

    // exists is for who has looked for the folders already.
    internal void ClosePresentSharedMediaFolderNotices(Func<string, bool> exists)
    {
        foreach (SharedMediaFolderNoticeEntry entry in _sharedMediaFolderNotices.Values.ToArray())
        {
            if (exists(GetLocation(entry)))
                RemoveSharedMediaFolderNotice(entry);
        }
    }

    // Where the folders would be that the open notices are about.
    internal IEnumerable<string> GetNoticedSharedMediaFolders() => _sharedMediaFolderNotices.Values.Select(GetLocation);

    private string GetLocation(SharedMediaFolderNoticeEntry entry)
        => (AppServices.GetService<SharedMediaFolderService>()?.Current ?? SharedMediaFolders.Default).GetLocation(entry.Name);

    // A scene editor that has no project releases its own notices and dismissals as it closes.
    internal void ReleaseSharedMediaFolderNoticeOwner(object owner)
    {
        foreach (SharedMediaFolderNoticeEntry entry in _sharedMediaFolderNotices.Values.ToArray())
        {
            if (entry.Owners.Remove(owner) && entry.Owners.Count == 0)
                RemoveSharedMediaFolderNotice(entry);
        }

        _dismissedSharedMediaFolderNotices.RemoveWhere(item => ReferenceEquals(item.Owner, owner));
    }

    // Project notices go with their project, and so does a dismissal: opening the project again shows them again.
    private void CloseSharedMediaFolderNoticesOfUnloadedProjects()
    {
        if (_sharedMediaFolderNotices.Count == 0
            && _dismissedSharedMediaFolderNotices.Count == 0
            && _notifiedSharedMediaFolderRemoteMismatches.Count == 0)
            return;

        foreach (SharedMediaFolderNoticeEntry entry in _sharedMediaFolderNotices.Values.ToArray())
        {
            entry.Owners.RemoveWhere(owner => owner is Project project && _sessions.Find(project) is null);
            if (entry.Owners.Count == 0)
                RemoveSharedMediaFolderNotice(entry);
        }

        _dismissedSharedMediaFolderNotices.RemoveWhere(item => item.Owner is Project project && _sessions.Find(project) is null);
        _notifiedSharedMediaFolderRemoteMismatches.RemoveWhere(item =>
            item.Owner is Project project && _sessions.Find(project) is null);
    }

    private void RemoveSharedMediaFolderNotice(SharedMediaFolderNoticeEntry entry)
    {
        if (!_sharedMediaFolderNotices.Remove(entry.Name, out _))
            return;
        entry.Cancellation.Cancel();
        entry.Cancellation.Dispose();
    }
}
