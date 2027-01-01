using Beutl.Animation;
using Beutl.Engine;
using Beutl.Services;

namespace Beutl.PropertyAdapters;

internal static class InitialValues
{
    // What the property has in an object that is added to a scene, or null where that is its default.
    public static object? Find(IProperty property)
    {
        if (ComponentAnimations.GetSeparatedProperty(property) is { } separated)
            return ComponentAnimations.GetComponentValue(property, Find(separated));

        if (property.GetOwnerObject() is not IHasInitialValues owner
            || Activator.CreateInstance(owner.GetType()) is not EngineObject added
            || added.Properties.FirstOrDefault(other => other.Name == property.Name) is not { } initial)
        {
            return null;
        }

        object? before = initial.Value;
        ((IHasInitialValues)added).SetInitialValues();
        return Equals(initial.Value, before) ? null : initial.Value;
    }
}
