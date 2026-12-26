using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Sessions;

// The elements that left the scenes of a project since a save settled their files. The editor's auto-save deletes the file
// of an element that left its scene (AutoSaveService), and the scene then drops the exclusion that the removal left. It
// learns of the element from the edit that removed it. A file session saves whole projects instead of what an edit
// changed, so it keeps the elements it saw leave, whatever removed them, and ProjectOperations.Save settles them.
internal sealed class DetachedElementFiles : IDisposable
{
    private readonly object _sync = new();
    private readonly Project _project;

    // The handler on each scene's Children, to take it off again.
    private readonly Dictionary<Scene, Action<Element>> _watched = new(ReferenceEqualityComparer.Instance);

    // The scene each element left last. One that came back is told by its parent when the save settles it.
    private readonly Dictionary<Element, Scene> _detached = new(ReferenceEqualityComparer.Instance);
    private bool _disposed;

    public DetachedElementFiles(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);

        _project = project;
        project.Items.Attached += OnItemAttached;
        project.Items.Detached += OnItemDetached;
        foreach (Scene scene in project.Items.OfType<Scene>())
        {
            Watch(scene);
        }
    }

    // Whether an element that left a scene waits for a save to settle it.
    public bool HasPending
    {
        get
        {
            lock (_sync)
            {
                return _detached.Count > 0;
            }
        }
    }

    // The elements that left a scene and are not settled yet, with the scene each left.
    public (Element Element, Scene Scene)[] Pending()
    {
        lock (_sync)
        {
            return [.. _detached.Select(static pair => (pair.Key, pair.Value))];
        }
    }

    // The files of these are dealt with: deleted, gone already, or not the project's to delete.
    public void Settle(IEnumerable<Element> elements)
    {
        lock (_sync)
        {
            foreach (Element element in elements)
            {
                _detached.Remove(element);
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _project.Items.Attached -= OnItemAttached;
            _project.Items.Detached -= OnItemDetached;
            foreach ((Scene scene, Action<Element> handler) in _watched)
            {
                scene.Children.Detached -= handler;
            }

            _watched.Clear();
            _detached.Clear();
        }
    }

    private void OnItemAttached(ProjectItem item)
    {
        if (item is Scene scene)
        {
            Watch(scene);
        }
    }

    private void OnItemDetached(ProjectItem item)
    {
        lock (_sync)
        {
            if (item is Scene scene && _watched.Remove(scene, out var handler))
                scene.Children.Detached -= handler;
        }
    }

    private void Watch(Scene scene)
    {
        lock (_sync)
        {
            if (_disposed || _watched.ContainsKey(scene))
            {
                return;
            }

            Action<Element> handler = element =>
            {
                lock (_sync)
                {
                    if (!_disposed)
                    {
                        _detached[element] = scene;
                    }
                }
            };
            _watched.Add(scene, handler);
            scene.Children.Detached += handler;
        }
    }
}
