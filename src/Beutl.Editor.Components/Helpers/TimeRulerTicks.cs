using System.Globalization;
using Beutl.Configuration;

namespace Beutl.Editor.Components.Helpers;

/// <summary>
/// The ticks of a ruler at one zoom: at round times, or round frame numbers, with a text at every so many of them.
/// </summary>
/// <remarks>
/// A tick stands on a number of the unit that the texts count in: frames, or hundredths of a second where times are
/// written as such. The step between two texts is the smallest round one that leaves them room, and the ticks between
/// them divide it.
/// </remarks>
internal readonly struct TimeRulerTicks
{
    /// <summary>The least distance between two texts, in pixels.</summary>
    public const double MinTextDistance = 80;

    /// <summary>The least distance between two ticks, in pixels.</summary>
    public const double MinTickDistance = 7;

    private static readonly long[] s_hundredths = [1, 2, 5, 10, 20, 50];
    // The steps from a second to half a day, in seconds. A longer one is a round number of days.
    private static readonly long[] s_seconds =
        [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200];

    private readonly TimeDisplayFormat _format;
    private readonly Rational _frameRate;
    private readonly TimecodeCounting _counting;
    // The units that a second has in the texts.
    private readonly long _base;
    private readonly long _tickStep;
    private readonly long _textStep;

    private TimeRulerTicks(TimeDisplayFormat format, Rational frameRate, double pixelsPerSecond)
    {
        _format = format;
        _frameRate = frameRate;
        _counting = TimecodeCounting.For(frameRate);
        _base = format == TimeDisplayFormat.Time ? 100 : (long)_counting.Base;
        // Drop-frame timecode keeps up with the clock. Other timecodes and frame numbers run behind it as much as the rate is off.
        bool keepsUp = format == TimeDisplayFormat.Time || (format == TimeDisplayFormat.Timecode && _counting.Dropped > 0);
        UnitsPerSecond = keepsUp ? _base : frameRate.ToDouble();

        double pixelsPerUnit = pixelsPerSecond / UnitsPerSecond;
        foreach (long step in GetSteps(format, _base))
        {
            _textStep = step;
            if (step * pixelsPerUnit >= MinTextDistance) break;
        }

        foreach (long step in GetSteps(format, _base))
        {
            _tickStep = step;
            if (step >= _textStep || (step * pixelsPerUnit >= MinTickDistance && _textStep % step == 0)) break;
        }
    }

    /// <summary>The ticks at <paramref name="pixelsPerSecond"/>, for texts in <paramref name="format"/>.</summary>
    public static TimeRulerTicks Create(double pixelsPerSecond, Rational frameRate, TimeDisplayFormat format)
        => new(format, frameRate, pixelsPerSecond);

    private double UnitsPerSecond { get; }

    /// <summary>The number of ticks from one text to the next.</summary>
    public int TicksPerText => (int)(_textStep / _tickStep);

    /// <summary>Whether the tick is halfway from one text to the next.</summary>
    public bool IsHalfway(long index) => index % TicksPerText * 2 == TicksPerText;

    /// <summary>A tick at or a little before <paramref name="time"/>, and never before the start.</summary>
    public long GetIndexBefore(MediaTime time)
        => Math.Max(0, (long)Math.Floor(time.ToSeconds() * UnitsPerSecond / _tickStep) - 1);

    /// <summary>The time that the tick stands at.</summary>
    public MediaTime GetTime(long index)
    {
        long number = index * _tickStep;
        if (_format == TimeDisplayFormat.Time)
            return MediaTime.FromSeconds(number / 100d);

        // A drop-frame timecode skips the first numbers of most minutes. A tick on one of them stands at the frame after.
        if (_format == TimeDisplayFormat.Timecode && _counting.Dropped > 0)
        {
            ulong seconds = (ulong)(number / _base);
            if (_counting.TryGetFrame(seconds / 3600, seconds / 60 % 60, seconds % 60, (ulong)(number % _base), out long frame, out _))
                number = frame;
        }

        return MediaTime.FromFrames(number, _frameRate);
    }

    /// <summary>
    /// The text of the tick, such as <c>0:05</c>, or <c>10f</c> between two seconds; <see langword="null"/> for a tick
    /// without one.
    /// </summary>
    /// <param name="index">The number of the tick from the start.</param>
    /// <param name="isPart">Whether the text only says where between two seconds the tick is.</param>
    public string? GetText(long index, out bool isPart)
    {
        isPart = false;
        long number = index * _tickStep;
        if (number % _textStep != 0) return null;
        if (_format == TimeDisplayFormat.Frames) return number.ToString(CultureInfo.InvariantCulture);

        long seconds = number / _base;
        long rest = number % _base;
        isPart = rest != 0;
        if (isPart)
        {
            return _format == TimeDisplayFormat.Time
                ? string.Create(CultureInfo.InvariantCulture, $".{rest:00}").TrimEnd('0')
                : string.Create(CultureInfo.InvariantCulture, $"{rest}f");
        }

        return seconds >= 3600
            ? string.Create(CultureInfo.InvariantCulture, $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{seconds / 60}:{seconds % 60:00}");
    }

    private static IEnumerable<long> GetSteps(TimeDisplayFormat format, long second)
        => format switch
        {
            TimeDisplayFormat.Frames => GetDecimalSteps(1),
            TimeDisplayFormat.Time => s_hundredths.Concat(GetLongSteps(second)),
            _ => GetFrameSteps(second).Concat(GetLongSteps(second)),
        };

    // The frames that divide a second into round parts, such as 1, 5, 10, and 15 of 30, or 1, 6, and 12 of 24.
    private static IEnumerable<long> GetFrameSteps(long second)
    {
        int round = second % 5 == 0 ? 5 : 6;
        for (long step = 1; step <= second / 2; step += step == 1 ? round - 1 : round)
        {
            if (second % step == 0) yield return step;
        }
    }

    private static IEnumerable<long> GetLongSteps(long second)
        => s_seconds.Select(seconds => seconds * second).Concat(GetDecimalSteps(86400 * second));

    private static IEnumerable<long> GetDecimalSteps(long unit)
    {
        for (long step = unit; step < long.MaxValue / 100; step *= 10)
        {
            yield return step;
            yield return step * 2;
            yield return step * 5;
        }
    }
}
