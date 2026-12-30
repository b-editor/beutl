using Beutl.Engine;
using Beutl.Serialization;

namespace Beutl.ProjectSystem;

// The shared part of a named scene input and a placement's value for one: an object that only holds the value, in
// the properties PropertyNames lists.
public abstract partial class SceneInputContent : Hierarchical, INotifyEdited
{
    private protected SceneInputContent()
    {
        ScanProperties<SceneInputContent>();
        Holder.ValueChanged += OnHolderChanged;
        Holder.Edited += (sender, e) => Edited?.Invoke(sender, e);
        PropertyNames.CollectionChanged += (_, _) => UpdateSavedPropertyNames();
    }

    // Raised when the value changes, not when the name does, which the frame does not show.
    public event EventHandler? Edited;

    private protected void RaiseEdited() => Edited?.Invoke(this, EventArgs.Empty);

    // An object of the type whose property the value was made from. It only holds the value, in the properties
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
