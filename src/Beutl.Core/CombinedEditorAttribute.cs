using System.ComponentModel.DataAnnotations;

namespace Beutl;

// Shows this property and the one named Second, or the ones named Second and Third, as one value: one row of the property
// panel, where a vector editor shows them side by side, one layer of the inline view and one row of the graph editor. Each
// keeps its own value, keyframes and expression. Two float or int properties join as a point or a size, and three float
// properties as a Vector3, when an EngineObject holds them; those of another owner keep a row each. Name and
// ResourceType give the row's name, as they do a property's in DisplayAttribute; without them, the row takes the first
// property's name.
[AttributeUsage(AttributeTargets.Property)]
public sealed class CombinedEditorAttribute(string second) : Attribute
{
    public CombinedEditorAttribute(string second, string third)
        : this(second)
    {
        Third = third;
    }

    public string Second { get; } = second;

    public string? Third { get; }

    public string? Name { get; set; }

    public Type? ResourceType { get; set; }

    // Whether the properties take a row each until the user joins them. False shows them as one row until the user
    // separates them. Properties that already act as one, through a shared expression, a shared link or a scene input
    // that holds them together, start as one row either way.
    public bool IsSeparatedByDefault { get; set; }

    public string? GetName() => new DisplayAttribute { Name = Name, ResourceType = ResourceType }.GetName();

    // The names of the properties that this joins to the one it is on, in their order.
    internal string[] OtherNames => Third is { } third ? [Second, third] : [Second];

    // The properties of the first group in owner that names property, in the attribute's order. Null when no group names
    // it, or that group names a property owner does not have.
    internal static IProperty[]? FindMembers(CoreObject owner, IProperty property)
    {
        IReadOnlyList<IProperty> properties = owner.Properties;
        foreach (IProperty first in properties)
        {
            if (first.GetAttributes()?.OfType<CombinedEditorAttribute>().FirstOrDefault() is not { } attribute) continue;

            string[] others = attribute.OtherNames;
            if (!ReferenceEquals(first, property) && !others.Contains(property.Name)) continue;

            IProperty?[] members = [first, .. others.Select(name => properties.FirstOrDefault(other => other.Name == name))];
            if (members.Contains(null)) return null;

            return members!;
        }

        return null;
    }
}
