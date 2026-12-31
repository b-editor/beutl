using System.Collections;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Beutl.Graphics;

namespace Beutl.Media.Mattes;

/// <summary>One stroke of the brush that corrects what the removal of a background keeps. It cannot be changed.</summary>
/// <remarks>
/// Without a reach it holds on its own frame, just as it was painted. With one, what was painted over is looked for: it is cut out along its
/// edge, and followed on the frames around as far as the reach goes.
/// </remarks>
public sealed class BackgroundRemovalStroke : IEquatable<BackgroundRemovalStroke>
{
    /// <summary>The reach of a stroke that holds on every frame of its video.</summary>
    public const int WholeVideo = int.MaxValue;

    /// <summary>More points than a hand makes in one stroke.</summary>
    public const int MaxPoints = 4096;

    // A hundredth of a pixel of a small video, and what a file keeps, so that a stroke is the same after it was saved.
    private const int Digits = 5;

    /// <param name="frame">The frame of the file that was painted on, counted at the video's own frame rate, and 0 for an image.</param>
    /// <param name="keeps">Whether what is painted is kept, or removed.</param>
    /// <param name="radiusX">Half the width of the brush, as a share of the width of the picture.</param>
    /// <param name="radiusY">Half the height of the brush, as a share of the height of the picture.</param>
    /// <param name="reach">How many frames on each side of its own the stroke holds on, or <see cref="WholeVideo"/>.</param>
    /// <param name="points">
    /// The middle of the brush along the stroke, as shares of the width and the height of the picture from its top left. A stroke that comes
    /// from past the edge has points off the picture.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">One of the values does not make a stroke.</exception>
    public BackgroundRemovalStroke(int frame, bool keeps, float radiusX, float radiusY, int reach, IEnumerable<Point> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentOutOfRangeException.ThrowIfNegative(frame);
        ArgumentOutOfRangeException.ThrowIfNegative(reach);
        Frame = frame;
        Keeps = keeps;
        RadiusX = Round(radiusX);
        RadiusY = Round(radiusY);
        Reach = reach;
        Points = [.. points.Select(static point => new Point(Round(point.X), Round(point.Y)))];
        if (!IsRadius(RadiusX))
            throw new ArgumentOutOfRangeException(nameof(radiusX), radiusX, "A brush has a size, and none is larger than the picture.");
        if (!IsRadius(RadiusY))
            throw new ArgumentOutOfRangeException(nameof(radiusY), radiusY, "A brush has a size, and none is larger than the picture.");
        if (Points.Length is 0 or > MaxPoints || !Points.All(IsNear))
            throw new ArgumentOutOfRangeException(nameof(points), "A stroke has points on the picture or near it.");
    }

    public int Frame { get; }

    public bool Keeps { get; }

    public float RadiusX { get; }

    public float RadiusY { get; }

    public int Reach { get; }

    public ImmutableArray<Point> Points { get; }

    /// <summary>Whether the stroke has a say in a frame: its own, or one within its reach.</summary>
    public bool Covers(int frame) => Math.Abs((long)frame - Frame) <= Reach;

    public bool Equals(BackgroundRemovalStroke? other)
        => ReferenceEquals(this, other)
            || (other != null && Frame == other.Frame && Keeps == other.Keeps && RadiusX == other.RadiusX && RadiusY == other.RadiusY
                && Reach == other.Reach && Points.AsSpan().SequenceEqual(other.Points.AsSpan()));

    public override bool Equals(object? obj) => Equals(obj as BackgroundRemovalStroke);

    public override int GetHashCode() => HashCode.Combine(Frame, Keeps, RadiusX, Reach, Points.Length, Points[0], Points[^1]);

    private static float Round(float value) => MathF.Round(value, Digits);

    private static bool IsRadius(float value) => value is > 0 and <= 1;

    // NaN is none of them.
    private static bool IsNear(Point point) => point is { X: >= -1 and <= 2, Y: >= -1 and <= 2 };
}

/// <summary>
/// The strokes of the brush that correct what the removal of a background keeps, in the order they were painted. It cannot be changed, and
/// two with the same strokes are equal.
/// </summary>
/// <remarks>Where strokes of one frame lie over each other, the last one holds.</remarks>
[JsonConverter(typeof(BackgroundRemovalStrokesJsonConverter))]
public sealed class BackgroundRemovalStrokes : IReadOnlyList<BackgroundRemovalStroke>, IEquatable<BackgroundRemovalStrokes>
{
    /// <summary>More strokes than anyone paints, so that a file cannot have any number of them followed.</summary>
    public const int MaxCount = 1024;

    private readonly ImmutableArray<BackgroundRemovalStroke> _strokes;
    private readonly Lazy<int> _places;

    /// <exception cref="ArgumentOutOfRangeException">There are more than <see cref="MaxCount"/>.</exception>
    public BackgroundRemovalStrokes(IEnumerable<BackgroundRemovalStroke> strokes)
    {
        ArgumentNullException.ThrowIfNull(strokes);
        _strokes = [.. strokes];
        ArgumentOutOfRangeException.ThrowIfGreaterThan(_strokes.Length, MaxCount, nameof(strokes));
        foreach (BackgroundRemovalStroke stroke in _strokes)
            ArgumentNullException.ThrowIfNull(stroke, nameof(strokes));
        _places = new Lazy<int>(CountPlaces);
    }

    public static BackgroundRemovalStrokes Empty { get; } = new([]);

    public int Count => _strokes.Length;

    public BackgroundRemovalStroke this[int index] => _strokes[index];

    // In how many places something was painted. Strokes of one frame and one kind that touch are one, however many a hand made of it.
    internal int Places => _places.Value;

    /// <summary>These strokes and one more.</summary>
    public BackgroundRemovalStrokes Add(BackgroundRemovalStroke stroke) => new(_strokes.Add(stroke));

    public bool Equals(BackgroundRemovalStrokes? other)
        => ReferenceEquals(this, other) || (other != null && _strokes.AsSpan().SequenceEqual(other._strokes.AsSpan()));

    public override bool Equals(object? obj) => Equals(obj as BackgroundRemovalStrokes);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (BackgroundRemovalStroke stroke in _strokes)
            hash.Add(stroke);
        return hash.ToHashCode();
    }

    public IEnumerator<BackgroundRemovalStroke> GetEnumerator() => ((IEnumerable<BackgroundRemovalStroke>)_strokes).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private int CountPlaces()
    {
        var first = new int[_strokes.Length];
        int count = 0;
        for (int i = 0; i < first.Length; i++)
        {
            first[i] = i;
            count++;
            for (int j = 0; j < i; j++)
            {
                if (Find(j) == Find(i) || !Touch(_strokes[i], _strokes[j]))
                    continue;
                first[Find(j)] = Find(i);
                count--;
            }
        }

        return count;

        int Find(int index)
        {
            while (first[index] != index)
                index = first[index];
            return index;
        }
    }

    // Points of a stroke are closer to each other than the brush is wide, so theirs tell.
    private static bool Touch(BackgroundRemovalStroke a, BackgroundRemovalStroke b)
    {
        if (a.Frame != b.Frame || a.Keeps != b.Keeps)
            return false;

        float x = a.RadiusX + b.RadiusX, y = a.RadiusY + b.RadiusY;
        foreach (Point point in a.Points)
        {
            foreach (Point other in b.Points)
            {
                float awayX = (point.X - other.X) / x, awayY = (point.Y - other.Y) / y;
                if ((awayX * awayX) + (awayY * awayY) <= 1)
                    return true;
            }
        }

        return false;
    }
}

// A project can come from anyone: what is no stroke is left out rather than fail the project.
internal sealed class BackgroundRemovalStrokesJsonConverter : JsonConverter<BackgroundRemovalStrokes>
{
    private const string Whole = "Whole";

    public override BackgroundRemovalStrokes Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            return BackgroundRemovalStrokes.Empty;

        var strokes = new List<BackgroundRemovalStroke>();
        foreach (JsonElement item in document.RootElement.EnumerateArray())
        {
            if (strokes.Count < BackgroundRemovalStrokes.MaxCount && Read(item) is { } stroke)
                strokes.Add(stroke);
        }

        return strokes.Count == 0 ? BackgroundRemovalStrokes.Empty : new BackgroundRemovalStrokes(strokes);
    }

    public override void Write(Utf8JsonWriter writer, BackgroundRemovalStrokes value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (BackgroundRemovalStroke stroke in value)
        {
            writer.WriteStartObject();
            writer.WriteNumber(nameof(stroke.Frame), stroke.Frame);
            writer.WriteBoolean(nameof(stroke.Keeps), stroke.Keeps);
            writer.WriteNumber(nameof(stroke.RadiusX), stroke.RadiusX);
            writer.WriteNumber(nameof(stroke.RadiusY), stroke.RadiusY);
            if (stroke.Reach == BackgroundRemovalStroke.WholeVideo)
                writer.WriteString(nameof(stroke.Reach), Whole);
            else
                writer.WriteNumber(nameof(stroke.Reach), stroke.Reach);
            // X and Y in turn, as a stroke has many of them.
            writer.WriteStartArray(nameof(stroke.Points));
            foreach (Point point in stroke.Points)
            {
                writer.WriteNumberValue(point.X);
                writer.WriteNumberValue(point.Y);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    // TryGetInt32 and TryGetSingle throw for a value that is no number.
    private static bool TryGetSingle(JsonElement item, string name, out float value)
    {
        value = 0;
        return item.TryGetProperty(name, out JsonElement found) && found.ValueKind == JsonValueKind.Number && found.TryGetSingle(out value);
    }

    private static BackgroundRemovalStroke? Read(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty(nameof(BackgroundRemovalStroke.Frame), out JsonElement frame)
            || frame.ValueKind != JsonValueKind.Number || !frame.TryGetInt32(out int number)
            || !item.TryGetProperty(nameof(BackgroundRemovalStroke.Keeps), out JsonElement keeps)
            || keeps.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !TryGetSingle(item, nameof(BackgroundRemovalStroke.RadiusX), out float radiusX)
            || !TryGetSingle(item, nameof(BackgroundRemovalStroke.RadiusY), out float radiusY)
            || !item.TryGetProperty(nameof(BackgroundRemovalStroke.Points), out JsonElement points)
            || points.ValueKind != JsonValueKind.Array
            || points.GetArrayLength() is var length && (length % 2 != 0 || length > 2 * BackgroundRemovalStroke.MaxPoints))
        {
            return null;
        }

        // Without a reach that can be read, only its own frame.
        int reach = 0;
        if (item.TryGetProperty(nameof(BackgroundRemovalStroke.Reach), out JsonElement far))
        {
            if (far.ValueKind == JsonValueKind.String && far.ValueEquals(Whole))
                reach = BackgroundRemovalStroke.WholeVideo;
            else if (far.ValueKind == JsonValueKind.Number)
                far.TryGetInt32(out reach);
        }

        var middles = new List<Point>(length / 2);
        for (int i = 0; i < length; i += 2)
        {
            if (points[i].ValueKind != JsonValueKind.Number || !points[i].TryGetSingle(out float x)
                || points[i + 1].ValueKind != JsonValueKind.Number || !points[i + 1].TryGetSingle(out float y))
            {
                return null;
            }

            middles.Add(new Point(x, y));
        }

        try
        {
            return new BackgroundRemovalStroke(number, keeps.GetBoolean(), radiusX, radiusY, reach, middles);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
