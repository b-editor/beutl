using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using Beutl.Extensibility;

namespace Beutl.PropertyAdapters;

public class EnginePropertyAdapter<T> : IPropertyAdapter<T>, IChildObjectSource
{
    private readonly Lazy<Attribute[]> _attributes;
    private readonly Lazy<DisplayAttribute?> _displayAttribute;
    private IObservable<T?>? _observable;

    public EnginePropertyAdapter(IProperty<T> property, CoreObject obj)
    {
        _attributes = new Lazy<Attribute[]>(() => property.GetAttributes() ?? []);
        _displayAttribute = new Lazy<DisplayAttribute?>(() => _attributes.Value.FirstOrDefault(i => i is DisplayAttribute) as DisplayAttribute);
        Object = obj;
        Property = property;
    }

    // For a property that attributes of another one describe.
    internal EnginePropertyAdapter(IProperty<T> property, CoreObject obj, Attribute[] attributes)
        : this(property, obj)
    {
        _attributes = new Lazy<Attribute[]>(attributes);
    }

    public CoreObject Object { get; }

    public IProperty<T> Property { get; }

    IEnumerable<object?> IChildObjectSource.GetChildObjects() => [Property];

    [field: AllowNull, MaybeNull] public Type ImplementedType => field ??= Object.GetType();

    public Type PropertyType => Property.ValueType;

    public string DisplayName
    {
        get
        {
            var displayAttr = _displayAttribute.Value;
            return displayAttr?.GetName() ?? Property.Name;
        }
    }

    public string? Description => _displayAttribute.Value?.GetDescription();

    public bool IsReadOnly => false;

    IProperty IPropertyAdapter.GetEngineProperty() => Property;

    Attribute[] IPropertyAdapter.GetAttributes() => _attributes.Value;

    public object? GetDefaultValue()
    {
        return InitialValues.Find(Property) ?? Property.DefaultValue;
    }

    public IObservable<T?> GetObservable()
    {
        return _observable ??= Property.GetObservable();
    }

    public T? GetValue()
    {
        return Property.Value;
    }

    public void SetValue(T? value)
    {
        Property.Value = value!;
    }
}
