using Beutl.Graphics;
using Beutl.Media;

namespace Beutl.ProjectSystem;

public partial class SceneMarker : Marker
{
    public SceneMarker()
    {
        ScanProperties<SceneMarker>();
    }

    public SceneMarker(MediaTime time, string? name = null, Color? color = null, string? note = null)
        : this()
    {
        Initialize(time, name, color, note);
    }

    // A point on the frame, in the scene's pixels, where the preview pins the marker while it shows the marker's frame.
    // Null for a marker of a time alone.
    public IProperty<Point?> Position { get; } = Property.CreateValue<Point?>(null);

    // Whether the marker is pinned to a point on the frame rather than marking a time alone.
    public bool IsPinned => Position.Value.HasValue;
}
