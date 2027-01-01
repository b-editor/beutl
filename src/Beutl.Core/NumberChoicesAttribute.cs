using System.ComponentModel.DataAnnotations;

namespace Beutl;

/// <summary>
/// An editor also has a list of these values of a number, such as the usual frame rates. Any other number can still be typed.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class NumberChoicesAttribute(params double[] choices) : Attribute
{
    public IReadOnlyList<double> Choices { get; } = choices;

    /// <summary>The name of the string in <see cref="ResourceType"/> that stands for 0, where 0 is no amount but turns the setting off.</summary>
    public string? ZeroName { get; set; }

    public Type? ResourceType { get; set; }

    public string? GetZeroName() => new DisplayAttribute { Name = ZeroName, ResourceType = ResourceType }.GetName();
}
