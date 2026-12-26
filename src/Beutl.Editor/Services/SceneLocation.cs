using Beutl.Animation;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// A place in a scene. Object references must be live objects of Scene.
// Range and LayerNumber describe a place whose object no longer exists, such as a deleted element's old span.
internal sealed record SceneLocation
{
    public required Scene Scene { get; init; }
    public Element? Element { get; init; }
    public CoreObject? TargetObject { get; init; }
    public CoreObject? PropertyOwner { get; init; }
    public string? PropertyName { get; init; }
    public ElementEdge? TransitionEdge { get; init; }
    public GraphModel? RootGraph { get; init; }
    public GraphModel? ContainingGraph { get; init; }
    public GraphNode? GraphNode { get; init; }
    public IKeyFrameAnimation? Animation { get; init; }
    public KeyFrame? KeyFrame { get; init; }
    public TimelineLayer? Layer { get; init; }
    public SceneMarker? Marker { get; init; }
    public TimeRange? Range { get; init; }
    public int? LayerNumber { get; init; }

    // Seeks here instead of the time an element or a span implies; a marker keeps its own time.
    // No location seeks while the player is playing, so locating never fights playback.
    public MediaTime? Time { get; init; }
}

[Flags]
internal enum SceneLocateOptions
{
    // Select, seek and show the place on the timeline. Only the timeline comes to the front.
    None = 0,
    RevealProperties = 1,
    OpenGraphEditor = 2,
    OpenNodeGraph = 4,
    OpenTransitionEditor = 8,

    // As RevealProperties where the property tab can be seen. It stays behind another tab, such as the one that asks for this.
    RevealVisibleProperties = 16,

    // What the Undisplayable Data tab does today.
    RevealDetails = RevealProperties | OpenGraphEditor | OpenNodeGraph | OpenTransitionEditor,
}

internal interface ISceneLocator
{
    void Locate(SceneLocation location, SceneLocateOptions options);
}
