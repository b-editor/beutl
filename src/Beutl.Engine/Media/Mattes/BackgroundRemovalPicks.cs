using System.Collections;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.Media.Mattes;

/// <summary>One click that picks a subject, or takes a part of one away.</summary>
/// <param name="Frame">The frame of the file that was clicked, counted at the video's own frame rate, and 0 for an image.</param>
/// <param name="X">Where, as a share of the width of the picture from its left.</param>
/// <param name="Y">Where, as a share of the height of the picture from its top.</param>
/// <param name="Adds">Whether the click adds to the subject, or takes away from it.</param>
/// <param name="Subject">Which subject the click is about.</param>
public readonly record struct BackgroundRemovalPick(int Frame, float X, float Y, bool Adds, int Subject);

/// <summary>
/// The clicks that pick the subjects to keep, in the order they were made. It cannot be changed, and two with the same clicks are equal.
/// </summary>
/// <remarks>
/// The clicks of one subject on one frame define that subject there, and it is followed from that frame: forwards up to the next frame
/// with clicks for it, and backwards from the first such frame.
/// </remarks>
[JsonConverter(typeof(BackgroundRemovalPicksJsonConverter))]
public sealed class BackgroundRemovalPicks : IReadOnlyList<BackgroundRemovalPick>, IEquatable<BackgroundRemovalPicks>
{
    /// <summary>More clicks than anyone makes, so that a file cannot have any number of subjects followed.</summary>
    public const int MaxCount = 1024;

    private readonly ImmutableArray<BackgroundRemovalPick> _picks;

    /// <exception cref="ArgumentOutOfRangeException">A click is not on a picture, or there are more than <see cref="MaxCount"/>.</exception>
    public BackgroundRemovalPicks(IEnumerable<BackgroundRemovalPick> picks)
    {
        ArgumentNullException.ThrowIfNull(picks);
        _picks = [.. picks];
        ArgumentOutOfRangeException.ThrowIfGreaterThan(_picks.Length, MaxCount, nameof(picks));
        foreach (BackgroundRemovalPick pick in _picks)
        {
            if (!IsValid(pick))
                throw new ArgumentOutOfRangeException(nameof(picks), pick, "A click is on a frame of a file and on its picture.");
        }
    }

    public static BackgroundRemovalPicks Empty { get; } = new([]);

    public int Count => _picks.Length;

    public BackgroundRemovalPick this[int index] => _picks[index];

    /// <summary>These clicks and one more.</summary>
    public BackgroundRemovalPicks Add(BackgroundRemovalPick pick) => new(_picks.Add(pick));

    public bool Equals(BackgroundRemovalPicks? other)
        => ReferenceEquals(this, other) || (other != null && _picks.AsSpan().SequenceEqual(other._picks.AsSpan()));

    public override bool Equals(object? obj) => Equals(obj as BackgroundRemovalPicks);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (BackgroundRemovalPick pick in _picks)
            hash.Add(pick);
        return hash.ToHashCode();
    }

    public IEnumerator<BackgroundRemovalPick> GetEnumerator() => ((IEnumerable<BackgroundRemovalPick>)_picks).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal static bool IsValid(in BackgroundRemovalPick pick)
        => pick.Frame >= 0 && pick.Subject >= 0 && pick.X is >= 0 and <= 1 && pick.Y is >= 0 and <= 1;
}

// A project can come from anyone: what is no click is left out rather than fail the project.
internal sealed class BackgroundRemovalPicksJsonConverter : JsonConverter<BackgroundRemovalPicks>
{
    public override BackgroundRemovalPicks Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            return BackgroundRemovalPicks.Empty;

        var picks = new List<BackgroundRemovalPick>();
        foreach (JsonElement item in document.RootElement.EnumerateArray())
        {
            if (picks.Count < BackgroundRemovalPicks.MaxCount && TryRead(item, out BackgroundRemovalPick pick))
                picks.Add(pick);
        }

        return picks.Count == 0 ? BackgroundRemovalPicks.Empty : new BackgroundRemovalPicks(picks);
    }

    public override void Write(Utf8JsonWriter writer, BackgroundRemovalPicks value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (BackgroundRemovalPick pick in value)
        {
            writer.WriteStartObject();
            writer.WriteNumber(nameof(pick.Frame), pick.Frame);
            writer.WriteNumber(nameof(pick.X), pick.X);
            writer.WriteNumber(nameof(pick.Y), pick.Y);
            writer.WriteBoolean(nameof(pick.Adds), pick.Adds);
            writer.WriteNumber(nameof(pick.Subject), pick.Subject);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    // TryGetInt32 and TryGetSingle throw for a value that is no number.
    private static bool TryGetNumber(JsonElement item, string name, out JsonElement value)
        => item.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Number;

    private static bool TryRead(JsonElement item, out BackgroundRemovalPick pick)
    {
        pick = default;
        if (item.ValueKind != JsonValueKind.Object
            || !TryGetNumber(item, nameof(pick.Frame), out JsonElement frame) || !frame.TryGetInt32(out int number)
            || !TryGetNumber(item, nameof(pick.X), out JsonElement x) || !x.TryGetSingle(out float left)
            || !TryGetNumber(item, nameof(pick.Y), out JsonElement y) || !y.TryGetSingle(out float top)
            || !item.TryGetProperty(nameof(pick.Adds), out JsonElement adds) || adds.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !TryGetNumber(item, nameof(pick.Subject), out JsonElement subject) || !subject.TryGetInt32(out int owner))
        {
            return false;
        }

        pick = new BackgroundRemovalPick(number, left, top, adds.GetBoolean(), owner);
        return BackgroundRemovalPicks.IsValid(pick);
    }
}
