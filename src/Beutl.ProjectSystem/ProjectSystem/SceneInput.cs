using Beutl.Engine;
using Beutl.Serialization;

namespace Beutl.ProjectSystem;

// A named value of a scene that the properties of the scene's objects can link to, so that one value drives all of
// them. Its keyframes count from the start of the scene.
public sealed partial class SceneInput : Hierarchical, INotifyEdited
{
    public SceneInput()
    {
        ScanProperties<SceneInput>();
        Holder.ValueChanged += OnHolderChanged;
        Holder.Edited += (sender, e) => Edited?.Invoke(sender, e);
        PropertyNames.CollectionChanged += (_, _) => UpdateSavedPropertyNames();
    }

    // Raised when the value changes, not when the name does, which the frame does not show.
    public event EventHandler? Edited;

    // An object of the type whose property the input was made from. It only holds the value, in the properties
    // PropertyNames lists, which gives it that property's type, editor, range, unit and keyframes. It is never drawn,
    // and its other properties keep their defaults and are not saved.
    public IProperty<EngineObject?> Holder { get; } = Property.CreateValue<EngineObject?>(null);

    // The properties of Holder that are the value: one, or those that a row of the property panel joins, such as X and Y.
    public IListProperty<string> PropertyNames { get; } = new ListProperty<string> { AffectsRender = false };

    // Those properties, in that order. Empty while the type of the holder is missing.
    public IReadOnlyList<IProperty> GetValueProperties()
    {
        if (Holder.Value is not { } holder || holder is IFallback)
        {
            return [];
        }

        var properties = new List<IProperty>(PropertyNames.Count);
        foreach (string name in PropertyNames)
        {
            if (holder.Properties.FirstOrDefault(property => property.Name == name) is { } property)
            {
                properties.Add(property);
            }
        }

        return properties;
    }

    // The input whose value property holds, or null.
    public static SceneInput? Find(IProperty property)
    {
        ArgumentNullException.ThrowIfNull(property);
        return
            property.GetOwnerObject() is { } owner
            && owner is IHierarchical { HierarchicalParent: SceneInput input }
            && ReferenceEquals(input.Holder.Value, owner)
            && input.PropertyNames.Contains(property.Name)
            ? input
            : null;
    }

    private void OnHolderChanged(object? sender, PropertyValueChangedEventArgs<EngineObject?> e)
    {
        if (e.OldValue is { } oldHolder)
        {
            oldHolder.SavedPropertyNames = null;
        }

        UpdateSavedPropertyNames();
    }

    private void UpdateSavedPropertyNames()
    {
        if (Holder.Value is { } holder)
        {
            holder.SavedPropertyNames = [.. PropertyNames];
        }
    }
}
