using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Graphics;

namespace Beutl.Editor.Services;

// Edits of where an object is and how it is turned, for commands that act on the object as a whole. The caller commits them.
internal static class PlacementEdits
{
    // Turns the object over from left to right, all the way when its scale moves.
    public static void FlipHorizontally(Drawable drawable, CompositionContext context)
    {
        if (PropertyLinks.FindEdited(CanonicalTransformLayout.Ensure(drawable, context).Scale.ScaleX) is IProperty<float> scale)
            Change(scale, value => -value);
    }

    // Moves the object, with all of its way when it moves. One that follows another object stays with it.
    public static void Shift(Drawable drawable, Vector by, CompositionContext context)
    {
        var translate = CanonicalTransformLayout.Ensure(drawable, context).Translate;
        if (!translate.X.HasExpression) Change(translate.X, value => value + by.X);
        if (!translate.Y.HasExpression) Change(translate.Y, value => value + by.Y);
    }

    private static void Change(IProperty<float> property, Func<float, float> change)
    {
        if (property.GetPropertyAnimation() is KeyFrameAnimation<float> { KeyFrames.Count: > 0 } animation)
        {
            foreach (KeyFrame<float> key in animation.KeyFrames.OfType<KeyFrame<float>>())
                key.Value.Value = change(key.Value.Value);
        }
        else
        {
            property.Value = change(property.Value);
        }
    }
}
