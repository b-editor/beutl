namespace Beutl;

/// <summary>
/// The property has an effect only while the property of the same object that <paramref name="property"/> names has one of
/// <paramref name="values"/>, or has any value where there are none of them. With several of these attributes, each has to hold. An editor leaves the property out otherwise,
/// and its value stays.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = true, AllowMultiple = true)]
public sealed class UsedWhenAttribute(string property, params object[] values) : Attribute
{
    public string Property { get; } = property;

    public IReadOnlyList<object> Values { get; } = values;
}
