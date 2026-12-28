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
    /// Adds a new instance of what the library offers to each of <paramref name="elements"/> that takes it and can be
    /// edited, as one step of the history. Returns whether any did.
    /// </summary>
    public static bool Add(
        IEnumerable<Element> elements, string format, Type type, string? libraryItemId, LibraryService? library, HistoryManager history)
    {
        ArgumentNullException.ThrowIfNull(elements);
        ArgumentNullException.ThrowIfNull(history);
        bool added = false;
        foreach (Element element in elements)
        {
            if (!ElementEditability.IsEditable(element) || FindTarget(element, format) is not { } target)
                continue;

            object instance = LibraryItemFactory.CreateInstance(library, libraryItemId, type);
            added |= (target, instance) switch
            {
                (Drawable drawable, FilterEffect effect) => AddTo<FilterEffect, FilterEffectGroup>(drawable.FilterEffect, group => group.Children, effect),
                (Drawable drawable, Transform transform) => AddTransform(drawable, transform),
                (Sound sound, AudioEffect effect) => AddTo<AudioEffect, AudioEffectGroup>(sound.Effect, group => group.Children, effect),
                _ => false,
            };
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

    private static bool AddTransform(Drawable drawable, Transform transform)
    {
        if (drawable.Transform.HasExpression) return false;

        CanonicalTransformLayout.Insert(drawable.Transform, transform);
        return true;
    }

    private static bool AddTo<T, TGroup>(IExpressionProperty<T?> property, Func<TGroup, IListProperty<T>> childrenOf, T item)
        where T : EngineObject
        where TGroup : T, new()
    {
        // An expression decides the value, so what is added would not show.
        if (property.HasExpression) return false;

        TGroup group = EngineObjectGroups.GetOrCreateGroup<T, TGroup>(property.Value, group => property.Value = group, childrenOf, out _);
        childrenOf(group).Add(item);
        return true;
    }
}
