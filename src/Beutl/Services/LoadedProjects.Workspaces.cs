namespace Beutl.Services;

internal sealed partial class LoadedProjects
{
    // The workspaces of the project files of every window. Held weakly, so that the ledger keeps no window alive; what
    // reserves files of a workspace holds it meanwhile.
    private readonly List<WeakReference<EditorWorkspace>> _workspaces = [];

    // Guards the reservations of every workspace of the application, so a workspace checks the ones whose files it
    // overlaps atomically, whichever window they belong to. Never held while waiting or while comparing files on disk,
    // and never while taking the lock an editor service has for the list of its own workspaces.
    internal object WorkspaceSync { get; } = new();

    // The workspaces that can overlap. Enumerated only while WorkspaceSync is held.
    internal IEnumerable<EditorWorkspace> Workspaces
    {
        get
        {
            foreach (WeakReference<EditorWorkspace> reference in _workspaces)
            {
                if (reference.TryGetTarget(out EditorWorkspace? workspace))
                    yield return workspace;
            }
        }
    }

    internal void AddWorkspace(EditorWorkspace workspace)
    {
        lock (WorkspaceSync)
        {
            _workspaces.RemoveAll(static reference => !reference.TryGetTarget(out _));
            _workspaces.Add(new WeakReference<EditorWorkspace>(workspace));
        }
    }

    internal void RemoveWorkspace(EditorWorkspace workspace)
    {
        lock (WorkspaceSync)
        {
            _workspaces.RemoveAll(reference =>
                !reference.TryGetTarget(out EditorWorkspace? target) || ReferenceEquals(target, workspace)
            );
        }
    }
}
