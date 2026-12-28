using System.Collections.Immutable;

namespace Beutl.Media;

/// <summary>A place on one axis of a variable font.</summary>
public readonly record struct FontAxisValue(string Axis, float Value);

/// <summary>
/// The places on the axes of a variable font that a text sets, such as <c>wdth</c> 75 for condensed letters. A font that
/// lacks an axis ignores it, and one that has it stops at the ends of its axis.
/// </summary>
/// <remarks>The weight axis, <c>wght</c>, is not among them: it follows <see cref="FontWeight"/>.</remarks>
public sealed class FontAxisValues : IEquatable<FontAxisValues>
{
    public static readonly FontAxisValues Empty = new([]);

    /// <param name="items">The places, of which the last one for an axis counts.</param>
    /// <exception cref="ArgumentException">
    /// An axis does not have four printable ASCII characters or is the weight axis, or a value is not a number.
    /// </exception>
    public FontAxisValues(IEnumerable<FontAxisValue> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var byAxis = new SortedDictionary<string, FontAxisValue>(StringComparer.Ordinal);
        foreach (FontAxisValue item in items)
        {
            OpenTypeTag.ThrowIfInvalid(item.Axis, nameof(items));
            if (item.Axis == OpenTypeTag.Weight)
                throw new ArgumentException("The weight axis follows the font weight.", nameof(items));
            if (!float.IsFinite(item.Value))
                throw new ArgumentException($"{item.Value} is no place on the axis '{item.Axis}'.", nameof(items));
            byAxis[item.Axis] = item;
        }

        Items = [.. byAxis.Values];
    }

    /// <summary>Gets the places in the order of the names of their axes.</summary>
    public ImmutableArray<FontAxisValue> Items { get; }

    /// <summary>Gets the place on the axis, or null when it is not set.</summary>
    public float? Find(string axis)
    {
        foreach (FontAxisValue item in Items)
        {
            if (item.Axis == axis) return item.Value;
        }

        return null;
    }

    public bool Equals(FontAxisValues? other)
        => ReferenceEquals(this, other) || (other is not null && Items.AsSpan().SequenceEqual(other.Items.AsSpan()));

    public override bool Equals(object? obj) => Equals(obj as FontAxisValues);

    public override int GetHashCode()
    {
        HashCode hash = new();
        foreach (FontAxisValue item in Items) hash.Add(item);
        return hash.ToHashCode();
    }

    public override string ToString() => string.Join(", ", Items.Select(item => $"{item.Axis}={item.Value}"));
}
