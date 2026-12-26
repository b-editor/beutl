using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tools;

// Rejects an edit that was planned from an analysis when the scene changed after the analysis began.
internal sealed class SceneAnalysisGuard : IDisposable
{
    private readonly IEditingSession _session;
    private readonly Scene _scene;
    private readonly HistoryManager _history;
    private readonly long _version;
    private readonly string _tool;
    private readonly string _analysis;
    private readonly HashSet<Scene> _observed = [];
    private int _edited;

    // Create it on the session, with the scene the analysis reads.
    public SceneAnalysisGuard(IEditingSession session, Scene scene, string tool, string analysis)
    {
        _session = session;
        _scene = scene;
        _history = session.History;
        _version = session.History.ChangeVersion;
        _tool = tool;
        _analysis = analysis;
        Observe(scene);
    }

    public void Observe(Scene scene)
    {
        if (_observed.Add(scene))
            scene.Edited += OnEdited;
    }

    public void ThrowIfEdited()
    {
        if (Volatile.Read(ref _edited) != 0)
            throw Stale();
    }

    public void Check(Scene scene)
    {
        if (
            !ReferenceEquals(scene, _scene)
            || !ReferenceEquals(_session.Root, scene)
            || !ReferenceEquals(_session.History, _history)
            || _history.ChangeVersion != _version
        )
        {
            throw Stale();
        }

        ThrowIfEdited();
    }

    public void ThrowStale() => throw Stale();

    public void Dispose()
    {
        foreach (Scene scene in _observed)
            scene.Edited -= OnEdited;
    }

    private void OnEdited(object? sender, EventArgs args) => Volatile.Write(ref _edited, 1);

    private ReconcileException Stale() =>
        new(
            new ToolError(
                ErrorCode.StaleHandle,
                $"The scene changed during {_analysis}.",
                Hint: $"Retry {_tool} on the current scene."
            )
        );
}
