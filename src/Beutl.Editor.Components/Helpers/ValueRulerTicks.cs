using System.Globalization;

namespace Beutl.Editor.Components.Helpers;

/// <summary>
/// The ticks of a ruler of values at one zoom: at round values, with a text at every so many of them.
/// </summary>
/// <remarks>
/// It is to values what <see cref="TimeRulerTicks"/> is to times. The step between two texts is the smallest of 1, 2,
/// and 5 times a power of ten that leaves them room, and the ticks between them divide it into round steps.
/// </remarks>
internal readonly struct ValueRulerTicks
{
    /// <summary>The least distance between two texts, in pixels.</summary>
    public const double MinTextDistance = 48;

    /// <summary>The least distance between two ticks, in pixels.</summary>
    public const double MinTickDistance = 7;

    /// <summary>The least distance between two lines across the graph, in pixels.</summary>
    public const double MinLineDistance = 20;

    // A double keeps 15 digits. A tick beyond them has no text of its own.
    private const double MaxIndex = 1e15;
    private const int MaxTicks = 4096;

    private readonly double _pixelsPerUnit;
    // The step between two texts is this many times this power of ten.
    private readonly int _factor;
    private readonly int _exponent;

    private ValueRulerTicks(double pixelsPerUnit)
    {
        TicksPerText = 1;
        TicksPerLine = 1;
        if (!(pixelsPerUnit > 0) || !double.IsFinite(pixelsPerUnit)) return;

        double units = MinTextDistance / pixelsPerUnit;
        if (!double.IsFinite(units)) return;

        _pixelsPerUnit = pixelsPerUnit;
        _exponent = (int)Math.Floor(Math.Log10(units));
        double fraction = units / Math.Pow(10, _exponent);
        _factor = fraction <= 1 ? 1 : fraction <= 2 ? 2 : 5;
        if (fraction > 5)
        {
            _factor = 1;
            _exponent++;
        }

        double text = TextStep * pixelsPerUnit;
        foreach (int count in _factor == 2 ? (ReadOnlySpan<int>)[10, 4, 2] : _factor == 5 ? [10, 5] : [10, 5, 2])
        {
            TicksPerText = count;
            if (text / count >= MinTickDistance) break;
        }

        TicksPerLine = TicksPerText;
        foreach (int count in (ReadOnlySpan<int>)[10, 5, 4, 2])
        {
            if (TicksPerText % count != 0 || text / count < MinLineDistance) continue;
            TicksPerLine = TicksPerText / count;
            break;
        }
    }

    /// <summary>The ticks at <paramref name="pixelsPerUnit"/>; there are none if it is not a positive number.</summary>
    public static ValueRulerTicks Create(double pixelsPerUnit) => new(pixelsPerUnit);

    /// <summary>The difference between the values of two texts.</summary>
    public double TextStep => _factor * Math.Pow(10, _exponent);

    /// <summary>The number of ticks from one text to the next.</summary>
    public int TicksPerText { get; }

    /// <summary>The number of ticks from one line across the graph to the next.</summary>
    public int TicksPerLine { get; }

    /// <summary>Whether the tick has a text.</summary>
    public bool HasText(long index) => index % TicksPerText == 0;

    /// <summary>Whether a line across the graph is at the tick.</summary>
    public bool HasLine(long index) => index % TicksPerLine == 0;

    /// <summary>Whether the tick is halfway from one text to the next.</summary>
    public bool IsHalfway(long index) => Math.Abs(index % TicksPerText) * 2 == TicksPerText;

    /// <summary>The ticks from <paramref name="bottom"/> up to <paramref name="top"/>, with their distances from the top.</summary>
    /// <param name="baseline">The distance of the value 0 from the top, in pixels.</param>
    /// <param name="top">The distance of the upper end from the top, in pixels.</param>
    /// <param name="bottom">The distance of the lower end from the top, in pixels.</param>
    public IEnumerable<(long Index, double Y)> GetTicks(double baseline, double top, double bottom)
    {
        double pixels = TextStep * _pixelsPerUnit / TicksPerText;
        double first = Math.Ceiling((baseline - bottom) / pixels);
        double last = Math.Floor((baseline - top) / pixels);
        if (!(Math.Abs(first) <= MaxIndex) || !(Math.Abs(last) <= MaxIndex) || last - first > MaxTicks) yield break;

        for (long index = (long)first; index <= (long)last; index++)
            yield return (index, baseline - (index * pixels));
    }

    /// <summary>The text of a tick that has one, such as <c>200</c> or <c>0.25</c>.</summary>
    /// <param name="index">The number of the tick from the value 0.</param>
    /// <param name="asPower">Whether to write it with a power of ten, such as <c>2e6</c>.</param>
    public string GetText(long index, bool asPower = false)
    {
        long number = index / TicksPerText * _factor;
        if (number == 0) return "0";

        double value = _exponent < 0 ? number / Math.Pow(10, -_exponent) : number * Math.Pow(10, _exponent);
        if (asPower) return value.ToString("0.##############e0", CultureInfo.CurrentCulture);

        // Only the decimals that the step has, so that the error of a double does not show.
        int decimals = Math.Clamp(-_exponent, 0, 15);
        return value.ToString(decimals == 0 ? "0" : "0." + new string('#', decimals), CultureInfo.CurrentCulture);
    }
}
