using System.Runtime.CompilerServices;
using SkiaSharp;

namespace Beutl.Media;

// A variable font registers once, as its default instance, so every weight resolves to that instance. This moves the
// typeface along its axes to the requested weight and places instead; one without axes, or already there, stays as it is.
internal sealed class FontInstances
{
    // An axis that moves makes an instance for each frame. The latest ones are kept, enough for a preview that plays a few
    // seconds over and over; text that still draws with an older one holds it.
    internal const int MaxInstances = 128;

    // The typeface each instance was made from, which has the same font data.
    private static readonly ConditionalWeakTable<SKTypeface, SKTypeface> s_sources = new();

    private readonly SKTypeface _typeface;
    private readonly Axis[] _axes;
    private readonly Dictionary<Position, LinkedListNode<(Position Position, SKTypeface Face)>> _faces = [];
    private readonly LinkedList<(Position Position, SKTypeface Face)> _latest = new();

    public FontInstances(SKTypeface typeface)
    {
        _typeface = typeface;
        SKFontVariationAxis[] axes = typeface.VariationDesignParameters;
        if (axes.Length == 0)
        {
            _axes = [];
            return;
        }

        SKFontVariationPositionCoordinate[] position = typeface.VariationDesignPosition;
        _axes = Array.ConvertAll(axes, axis =>
        {
            // A typeface created at a named instance sits at that instance rather than the axis default.
            int index = Array.FindIndex(position, coordinate => coordinate.Axis.Equals(axis.Tag));
            return new Axis(
                axis.Tag, axis.Tag.ToString(), axis.Min, axis.Max, axis.Default, index < 0 ? axis.Default : position[index].Value);
        });
    }

    internal int Count => _faces.Count;

    // The typeface with the font data of typeface: the one it was made from, or itself.
    public static SKTypeface SourceOf(SKTypeface typeface)
        => s_sources.TryGetValue(typeface, out SKTypeface? source) ? source : typeface;

    public SKTypeface Get(FontWeight weight, FontAxisValues? axes)
    {
        if (_axes.Length == 0) return _typeface;

        var position = new Position(new float[_axes.Length]);
        bool isMoved = false;
        for (int i = 0; i < _axes.Length; i++)
        {
            Axis axis = _axes[i];
            float? requested = axis.Name == OpenTypeTag.Weight ? (float)weight : axes?.Find(axis.Name);
            // Skia clamps to the axis as well; clamping first keeps a single instance per rendered position.
            float value = requested is { } place ? Math.Clamp(place, axis.Min, axis.Max) : axis.Position;
            position.Values[i] = value;
            isMoved |= value != axis.Position;
        }

        if (!isMoved) return _typeface;

        if (_faces.TryGetValue(position, out LinkedListNode<(Position Position, SKTypeface Face)>? node))
        {
            _latest.Remove(node);
            _latest.AddFirst(node);
            return node.Value.Face;
        }

        SKTypeface instance = Create(position);
        if (_faces.Count >= MaxInstances)
        {
            _faces.Remove(_latest.Last!.Value.Position);
            _latest.RemoveLast();
        }

        _faces.Add(position, _latest.AddFirst((position, instance)));
        return instance;
    }

    private SKTypeface Create(Position position)
    {
        var moved = new List<SKFontVariationPositionCoordinate>(_axes.Length);
        for (int i = 0; i < _axes.Length; i++)
        {
            // What is left out goes to the default of its axis.
            if (position.Values[i] != _axes[i].Default || position.Values[i] != _axes[i].Position)
                moved.Add(new() { Axis = _axes[i].Tag, Value = position.Values[i] });
        }

        if (_typeface.Clone([.. moved]) is not { } instance) return _typeface;

        s_sources.TryAdd(instance, _typeface);
        return instance;
    }

    private readonly record struct Axis(SKFourByteTag Tag, string Name, float Min, float Max, float Default, float Position);

    // A place on every axis of the typeface, in their order.
    private readonly struct Position(float[] values) : IEquatable<Position>
    {
        public float[] Values { get; } = values;

        public bool Equals(Position other) => Values.AsSpan().SequenceEqual(other.Values);

        public override bool Equals(object? obj) => obj is Position other && Equals(other);

        public override int GetHashCode()
        {
            HashCode hash = new();
            foreach (float value in Values) hash.Add(value);
            return hash.ToHashCode();
        }
    }
}
