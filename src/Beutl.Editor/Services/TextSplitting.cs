using Beutl.Animation;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;

namespace Beutl.Editor.Services;

/// <summary>Takes a text apart for the effects that act on its characters.</summary>
internal static class TextSplitting
{
    /// <summary>
    /// Has the text that <paramref name="added"/> has just been added to draw its characters one by one, where the effect, or one in
    /// it, acts on parts and would get the text in one piece. The caller commits both as one step of the history.
    /// </summary>
    public static void TurnOnFor(FilterEffect added)
    {
        if (added.ActsOnParts) TurnOn(added);
        foreach (FilterEffect nested in added.GetNestedEffects())
            TurnOnFor(nested);
    }

    private static void TurnOn(FilterEffect effect)
    {
        IHierarchical current = effect;
        while (current.HierarchicalParent is FilterEffect parent)
        {
            if (parent.GetNestedEffects().TakeWhile(before => !ReferenceEquals(before, current)).Any(MakesParts)) return;
            current = parent;
        }

        // Keyframes and expressions say when the text is taken apart.
        if (current.HierarchicalParent is TextBlock text && !AnimationSampler.IsAnimated(text.SplitByCharacters))
            text.SplitByCharacters.Value = true;
    }

    private static bool MakesParts(FilterEffect effect)
        => effect.IsEnabled.Value && (effect.MakesParts || effect.GetNestedEffects().Any(MakesParts));
}
