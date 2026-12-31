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
        Cost = MeasureCost();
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

    // What it takes to draw the stroke, in pictures of the size of the matte. See MeasureCost.
    internal double Cost { get; }

    // StrokeRaster looks at every pixel of the box around each piece of a stroke, which is large where two points are far apart. A piece
    // costs at the least what it takes to keep a point.
    private double MeasureCost()
    {
        double cost = 0;
        for (int i = 0; i < Points.Length; i++)
        {
            Point from = Points[Math.Max(0, i - 1)], to = Points[i];
            double width = Math.Min(1, Math.Abs(to.X - from.X) + (2 * RadiusX));
            double height = Math.Min(1, Math.Abs(to.Y - from.Y) + (2 * RadiusY));
            cost += Math.Max(1.0 / 32, width * height);
        }

        return cost;
    }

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

    // What all of them may cost to draw, which is hours of painting, so that the file of someone else cannot hold up the editor.
    internal const double MaxCost = 4096;
    // The pixels on each side by which places are told apart.
    private const int PlaceSide = 256;

    private readonly ImmutableArray<BackgroundRemovalStroke> _strokes;
    private readonly Lazy<int> _places;

    /// <exception cref="ArgumentOutOfRangeException">
    /// There are more than <see cref="MaxCount"/>, or more points of large brushes than a hand paints.
    /// </exception>
    public BackgroundRemovalStrokes(IEnumerable<BackgroundRemovalStroke> strokes)
    {
        ArgumentNullException.ThrowIfNull(strokes);
        _strokes = [.. strokes];
        ArgumentOutOfRangeException.ThrowIfGreaterThan(_strokes.Length, MaxCount, nameof(strokes));
        foreach (BackgroundRemovalStroke stroke in _strokes)
            ArgumentNullException.ThrowIfNull(stroke, nameof(strokes));
        Cost = _strokes.Sum(static stroke => stroke.Cost);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Cost, MaxCost, nameof(strokes));
        _places = new Lazy<int>(CountPlaces);
    }

    public static BackgroundRemovalStrokes Empty { get; } = new([]);

    public int Count => _strokes.Length;

    public BackgroundRemovalStroke this[int index] => _strokes[index];

    private double Cost { get; }

    // Whether one more can be added.
    internal bool HasRoomFor(BackgroundRemovalStroke stroke) => Count < MaxCount && Cost + stroke.Cost <= MaxCost;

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
        int count = 0;
        foreach (IGrouping<(int, bool), BackgroundRemovalStroke> kind in _strokes.GroupBy(static stroke => (stroke.Frame, stroke.Keeps)))
        {
            var raster = new StrokeRaster(PlaceSide, PlaceSide);
            foreach (BackgroundRemovalStroke stroke in kind)
                raster.Paint(stroke.Points.AsSpan(), stroke.RadiusX, stroke.RadiusY, keeps: true);
            // A stroke past the edge of the picture is one as well, though nothing of it is seen.
            count += Math.Max(1, raster.CountParts());
        }

        return count;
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
        double left = BackgroundRemovalStrokes.MaxCost;
        foreach (JsonElement item in document.RootElement.EnumerateArray())
        {
            if (strokes.Count >= BackgroundRemovalStrokes.MaxCount)
                break;
            if (Read(item) is not { } stroke || stroke.Cost > left)
                continue;
            strokes.Add(stroke);
            left -= stroke.Cost;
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
