namespace Beutl.Graphics.Rendering;

// One of the matrices that a drawable is drawn under in a frame. It is of the Transform of Owner, which was Transform then, or of
// nothing with a property, such as a transition, when there is no owner.
internal sealed record DrawnTransform(Drawable? Owner, Matrix Matrix)
{
    public Matrix Transform { get; init; } = Matrix.Identity;

    // What the transform turns around, in a content that had these bounds.
    public RelativePoint TransformOrigin { get; init; }

    public Rect Bounds { get; init; }

    // What a group holds beside the drawable, or beside the group that has it. The places of them all together are its bounds.
    public IReadOnlyList<DrawnTransform> Others { get; init; } = [];

    // Whether the origin is measured from the bounds, as a group does, or from the start of the content.
    public bool IsGroup { get; init; }

    public Point FindOrigin(Rect bounds) => TransformOrigin.ToPixels(bounds.Size) + (IsGroup ? bounds.Position : default(Point));
}
