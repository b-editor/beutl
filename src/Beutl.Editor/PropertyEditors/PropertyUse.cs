using System.Reactive.Linq;
using Beutl.Animation;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Beutl.Reactive;

namespace Beutl.Editor.PropertyEditors;

// Whether what a property says has an effect now, by its UsedWhenAttribute.
internal static class PropertyUse
{
    // Whether one of properties, which one editor edits, has an effect in one of the elements that others finds the owner's
    // counterpart in. Null when one of them always has.
    public static IObservable<bool>? Observe(IReadOnlyList<IProperty> properties, Func<CoreObject, IReadOnlyList<CoreObject?>>? others)
    {
        var uses = new List<IObservable<bool>>();
        foreach (IProperty property in properties)
        {
            UsedWhenAttribute[] conditions = [.. property.GetAttributes()?.OfType<UsedWhenAttribute>() ?? []];
            // What holds the value of a scene's input has its other properties at their defaults, whatever the scene has.
            if (conditions.Length == 0 || property.GetOwnerObject() is not CoreObject owner
                || owner is IHierarchical { HierarchicalParent: SceneInputContent })
            {
                return null;
            }

            foreach (CoreObject holder in others?.Invoke(owner).OfType<CoreObject>().Prepend(owner) ?? [owner])
            {
                uses.Add(conditions.Select(condition => Observe(holder, condition))
                    .CombineLatest(holds => holds.All(held => held)));
            }
        }

        return uses.Count == 0 ? null : uses.CombineLatest(used => used.Any(one => one)).DistinctUntilChanged();
    }

    private static IObservable<bool> Observe(CoreObject holder, UsedWhenAttribute condition)
        => holder.Properties.FirstOrDefault(property => property.Name == condition.Property) is { } property
            ? AnimationOperations.ObserveShownChanges(property).Select(_ => Holds(property, condition))
            : Observable.ReturnThenNever(true);

    // What changes over time can need the property at another time than now.
    private static bool Holds(IProperty property, UsedWhenAttribute condition)
        => property.GetPropertyAnimation() is not null
           || property is IExpressionProperty { HasExpression: true }
           || (condition.Values.Count == 0 ? property.Value is not null : condition.Values.Contains(property.Value));
}
