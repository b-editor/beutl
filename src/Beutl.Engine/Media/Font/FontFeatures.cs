using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Beutl.Converters;

namespace Beutl.Media;

/// <summary>
/// One OpenType feature and what it is set to: 0 turns it off, 1 turns it on, and a higher number picks one of its alternates.
/// </summary>
public readonly record struct FontFeature(string Tag, int Value);

/// <summary>
/// The OpenType features a text sets, such as <c>tnum</c> for figures of one width. A font that lacks a feature ignores it,
/// and a feature that is not in here keeps the state that shaping gives it: ligatures and kerning are on, most others off.
/// </summary>
/// <remarks>
/// Upright letters in a column take <c>vpal</c>, <c>vhal</c>, <c>vkrn</c> and <c>vkna</c> in place of <c>palt</c>,
/// <c>halt</c>, <c>kern</c> and <c>hkna</c>, so one setting serves both writing directions.
/// </remarks>
[JsonConverter(typeof(FontFeaturesJsonConverter))]
public sealed class FontFeatures : IEquatable<FontFeatures>
{
    public static readonly FontFeatures Empty = new([]);

    /// <param name="items">The features, of which the last one with a tag counts.</param>
    /// <exception cref="ArgumentException">A tag does not have four printable ASCII characters, or a value is negative.</exception>
    public FontFeatures(IEnumerable<FontFeature> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var byTag = new SortedDictionary<string, FontFeature>(StringComparer.Ordinal);
        foreach (FontFeature item in items)
        {
            OpenTypeTag.ThrowIfInvalid(item.Tag, nameof(items));
            ArgumentOutOfRangeException.ThrowIfNegative(item.Value, nameof(items));
            byTag[item.Tag] = item;
        }

        Items = [.. byTag.Values];
    }

    /// <summary>Gets the features in the order of their tags.</summary>
    public ImmutableArray<FontFeature> Items { get; }

    /// <summary>Gets what the feature is set to, or null when it is not set.</summary>
    public int? Find(string tag)
    {
        foreach (FontFeature item in Items)
        {
            if (item.Tag == tag) return item.Value;
        }

        return null;
    }

    /// <summary>Makes a copy with the feature set to <paramref name="value"/>, or without the feature for null.</summary>
    public FontFeatures With(string tag, int? value)
    {
        IEnumerable<FontFeature> others = Items.Where(item => item.Tag != tag);
        return new FontFeatures(value is { } set ? others.Append(new FontFeature(tag, set)) : others);
    }

    public bool Equals(FontFeatures? other)
        => ReferenceEquals(this, other) || (other is not null && Items.AsSpan().SequenceEqual(other.Items.AsSpan()));

    public override bool Equals(object? obj) => Equals(obj as FontFeatures);

    public override int GetHashCode()
    {
        HashCode hash = new();
        foreach (FontFeature item in Items) hash.Add(item);
        return hash.ToHashCode();
    }

    public override string ToString() => string.Join(", ", Items.Select(item => $"{item.Tag}={item.Value}"));
}
