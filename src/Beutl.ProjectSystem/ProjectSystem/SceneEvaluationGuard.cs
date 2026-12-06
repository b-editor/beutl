namespace Beutl.ProjectSystem;

// The scenes that scene references show on the current async flow, outermost first. A scene is on this path at most
// twice, as itself and as the one copy of itself it can hold: a scene that shows itself, directly or through other
// scenes, shows that copy once, and the reference inside the copy stays empty instead of recursing.
internal sealed class SceneEvaluationGuard
{
    private readonly AsyncLocal<Node?> _path = new();

    // Whether a reference in holder can show scene. holder, the scene the reference is drawn or mixed in, starts the path
    // while no reference has entered a scene yet, so a scene looks the same on its own and inside another; it is null
    // outside a scene.
    public bool CanEnter(Scene scene, Scene? holder) => CanEnter(scene, _path.Value ?? Start(holder));

    // Puts scene on the path until scope is disposed, or returns false when it cannot be shown there.
    public bool TryEnter(Scene scene, Scene? holder, out Scope scope)
    {
        Node? previous = _path.Value;
        Node? path = previous ?? Start(holder);
        if (!CanEnter(scene, path))
        {
            scope = default;
            return false;
        }

        _path.Value = new Node(scene, path);
        scope = new Scope(this, previous);
        return true;
    }

    // The path on the current flow, for an evaluation that runs later, as a filter effect's graph runs when the frame
    // renders.
    public Node? Capture() => _path.Value;

    // Puts back a path that Capture took until scope is disposed.
    public Scope Resume(Node? path)
    {
        var scope = new Scope(this, _path.Value);
        _path.Value = path;
        return scope;
    }

    private static Node? Start(Scene? holder) => holder is null ? null : new Node(holder, null);

    private static bool CanEnter(Scene scene, Node? path)
    {
        int count = 0;
        for (Node? node = path; node != null; node = node.Parent)
        {
            if (ReferenceEquals(node.Scene, scene) && ++count == 2)
                return false;
        }

        return true;
    }

    // A node never changes, so a flow that forks keeps the path it had.
    internal sealed record Node(Scene Scene, Node? Parent);

    // Restores the path that TryEnter found.
    internal readonly struct Scope(SceneEvaluationGuard? guard, Node? previous) : IDisposable
    {
        public void Dispose()
        {
            if (guard != null)
                guard._path.Value = previous;
        }
    }
}
