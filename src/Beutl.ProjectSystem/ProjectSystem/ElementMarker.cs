using Beutl.Media;

namespace Beutl.ProjectSystem;

// A marker on an element, or on a property of one of the element's objects. Its time counts from the element's start,
// as the element's own keyframes do, so it moves with the element, and copies of the element carry copies of it.
public sealed partial class ElementMarker : Marker
{
    public ElementMarker()
    {
        ScanProperties<ElementMarker>();
    }

    public ElementMarker(MediaTime time, string? name = null, Color? color = null, string? note = null)
        : this()
    {
        Initialize(time, name, color, note);
    }

    // The Id of the object whose property the marker is on, or null for a marker on the element itself. A copy of the
    // element gives its objects new Ids, and the copy's markers follow them, as a reference inside the copy does.
    public IProperty<Guid?> ObjectId { get; } = Property.CreateValue<Guid?>(null);

    // The name of that object's property.
    public IProperty<string?> PropertyName { get; } = Property.CreateValue<string?>(null);

    // Whether the marker names a property, whether or not that property can still be found.
    public bool TargetsProperty => ObjectId.Value.HasValue && !string.IsNullOrEmpty(PropertyName.Value);

    // Points the marker at property, which belongs to one of the element's objects.
    public void SetTarget(IProperty property)
    {
        ArgumentNullException.ThrowIfNull(property);
        if (property.GetOwnerObject() is not CoreObject owner)
            throw new ArgumentException("The property has no owner object.", nameof(property));

        ObjectId.Value = owner.Id.Value;
        PropertyName.Value = property.Name;
    }

    // Whether the marker is on property.
    public bool IsOn(IProperty property)
    {
        ArgumentNullException.ThrowIfNull(property);
        return TargetsProperty
            && property.GetOwnerObject() is CoreObject owner
            && owner.Id.Value == ObjectId.Value
            && property.Name == PropertyName.Value;
    }

    // The property the marker is on, looked up among the objects of element alone: Ids need not be unique in a scene, so
    // another element's object with the same Id must not be found. Null for a marker on the element itself, and for one
    // whose property is gone, as when its effect was removed.
    public IProperty? FindTarget(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (!TargetsProperty)
            return null;

        Guid id = ObjectId.Value!.Value;
        string name = PropertyName.Value!;
        foreach (CoreObject obj in ChildObjects.Walk(element, static obj => obj is ProjectItem).OfType<CoreObject>())
        {
            if (obj.Id.Value != id || obj is ElementMarker)
                continue;

            foreach (IProperty property in obj.Properties)
            {
                if (property.Name == name)
                    return property;
            }
        }

        return null;
    }
}
