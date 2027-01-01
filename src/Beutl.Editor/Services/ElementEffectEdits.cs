using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;

namespace Beutl.Editor.Services;

/// <summary>
/// Puts filter effects, transforms and audio effects on elements that exist, after those they have. An element takes them
/// on the object that shows what it draws or plays.
/// </summary>
internal static class ElementEffectEdits
{
    /// <summary>The object of <paramref name="element"/> that takes <paramref name="format"/>, or null without one.</summary>
    public static EngineObject? FindTarget(Element element, string format)
    {
        ArgumentNullException.ThrowIfNull(element);
        return format switch
        {
            KnownLibraryItemFormats.FilterEffect or KnownLibraryItemFormats.Transform => Find<Drawable>(element),
            KnownLibraryItemFormats.AudioEffect => Find<Sound>(element),
            _ => null,
        };
    }

    /// <summary>
    /// Whether an expression, such as a link to another element, gives what <paramref name="format"/> would be added to, so
    /// that it would not show.
    /// </summary>
    public static bool IsComputed(Element element, string format) => FindTarget(element, format) switch
    {
        Drawable drawable when format == KnownLibraryItemFormats.Transform => drawable.Transform.HasExpression,
        Drawable drawable => drawable.FilterEffect.HasExpression,
        Sound sound => sound.Effect.HasExpression,
        _ => false,
    };

    /// <summary>
    /// Adds a new instance of what the library offers to each of <paramref name="elements"/> that takes it, can be edited,
    /// and has no expression there, as one step of the history. Returns whether any did.
    /// </summary>
    public static bool Add(
        IEnumerable<Element> elements, string format, Type type, string? libraryItemId, LibraryService? library, HistoryManager history)
    {
        ArgumentNullException.ThrowIfNull(elements);
        ArgumentNullException.ThrowIfNull(history);
        bool added = false;
        foreach (Element element in elements)
        {
            if (!ElementEditability.IsEditable(element) || IsComputed(element, format) || FindTarget(element, format) is not { } target)
                continue;

            switch (target, LibraryItemFactory.CreateInstance(library, libraryItemId, type))
            {
                case (Drawable drawable, FilterEffect effect):
                    AddTo<FilterEffect, FilterEffectGroup>(drawable.FilterEffect, group => group.Children, effect);
                    TextSplitting.TurnOnFor(effect);
                    break;
                case (Drawable drawable, Transform transform):
                    CanonicalTransformLayout.Insert(drawable.Transform, transform);
                    break;
                case (Sound sound, AudioEffect effect):
                    AddTo<AudioEffect, AudioEffectGroup>(sound.Effect, group => group.Children, effect);
                    break;
                default:
                    continue;
            }

            added = true;
        }

        if (added)
            history.Commit(format == KnownLibraryItemFormats.Transform ? CommandNames.AddTransform : CommandNames.AddEffect);

        return added;
    }

    // What takes in the objects before it, such as a 3D scene, shows them all; without one the first object counts, as it
    // does for the element's name.
    private static T? Find<T>(Element element)
        where T : EngineObject
    {
        T[] objects = [.. element.Objects.OfType<T>()];
        return objects.LastOrDefault(obj => obj is IFlowOperator) ?? objects.FirstOrDefault();
    }

    private static void AddTo<T, TGroup>(IExpressionProperty<T?> property, Func<TGroup, IListProperty<T>> childrenOf, T item)
        where T : EngineObject
        where TGroup : T, new()
    {
        TGroup group = EngineObjectGroups.GetOrCreateGroup<T, TGroup>(property.Value, group => property.Value = group, childrenOf, out _);
        childrenOf(group).Add(item);
    }
}
