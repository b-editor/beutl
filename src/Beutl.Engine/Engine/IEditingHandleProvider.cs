using Beutl.Graphics;
using Beutl.Media;

namespace Beutl.Engine;

/// <summary>Editable points in the owning drawable's local logical coordinates.</summary>
/// <remarks>The host applies the drawable transform and commits edits to its history on release.</remarks>
public interface IEditingHandleProvider
{
    IReadOnlyList<EditingHandle> GetEditingHandles(EditingHandleQuery query);

    /// <summary>Non-interactive lines drawn beneath the handles, in the same local coordinates.</summary>
    IReadOnlyList<EditingGuideLine> GetEditingGuides(EditingHandleQuery query);

    /// <summary>Captures the mapping that moves a handle without a bound <see cref="EditingHandle.Property"/> for one drag.</summary>
    /// <remarks>The host invokes the returned action inside its edit session.</remarks>
    Action<Point> BeginEditingHandleDrag(string id, EditingHandleQuery query);
}

/// <summary>The displayed time a provider is asked about, and what the host knows of the drawable then.</summary>
public readonly record struct EditingHandleQuery(MediaTime Time)
{
    /// <summary>The drawable's local bounds, for a provider without a size of its own, or an empty rect when the host has none.</summary>
    public Rect FallbackBounds { get; init; }
}

/// <summary>A line between two points in the owning drawable's local logical coordinates.</summary>
public readonly record struct EditingGuideLine(Point Start, Point End);

/// <summary>An editable point and how the host writes its edits.</summary>
public sealed record EditingHandle(string Id, Point Position, string Label)
{
    /// <summary>The handle's color, or null for the host's default handle color.</summary>
    public Color? Color { get; init; }

    /// <summary>The property the handle edits, offset by the drag the way transform handles move their values.</summary>
    /// <remarks>
    /// When set, the host writes the property and the keyframes surrounding the current time.
    /// Otherwise the host calls BeginEditingHandleDrag.
    /// </remarks>
    public IProperty<Point>? Property { get; init; }
}
