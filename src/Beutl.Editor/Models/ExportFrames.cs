using System.Numerics;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Models;

/// <summary>
/// The scene times that an export renders: frame <c>n</c> is at the exact time of the first frame, at the scene's rate, plus
/// <c>n</c> frames at the export's rate, rounded to a flick once, midpoint away from zero as
/// <see cref="MediaTime.FromFrames"/> rounds. At the scene's rate that is the time of the scene's frame <c>first + n</c>.
/// </summary>
/// <remarks>
/// <para>
/// Where a frame is not a whole number of flicks, as at 59 fps, adding the two times rounded one by one can come out a flick
/// short of a cut (#6293).
/// </para>
/// <para>
/// A start that is not on a frame, as that of a scene shorter than a frame, is an exact number of flicks, and the frames count
/// from it.
/// </para>
/// </remarks>
internal readonly record struct ExportFrames
{
    private readonly Rational _rate;

    // Frame n is at (_offset + n * _step) / _divisor flicks, rounded, and then moved by Shift. A BigInteger, since the
    // products of the terms of two rates do not always fit in 128 bits.
    private readonly BigInteger _offset;
    private readonly BigInteger _step;
    private readonly BigInteger _divisor;

    public ExportFrames(Scene scene, MediaTime start, Rational rate)
    {
        _rate = rate;
        // A rate may have two negative terms. An unusable rate fails only when a frame is timed.
        BigInteger numerator = rate.Numerator;
        BigInteger denominator = rate.Denominator;
        if (denominator < 0)
            (numerator, denominator) = (-numerator, -denominator);

        Rational sceneRate = scene.GetFrameRate();
        long first = start.ToFrame(sceneRate, MidpointRounding.AwayFromZero);
        if (MediaTime.FromFrames(first, sceneRate) == start)
        {
            // first / sceneRate + n / rate seconds.
            _offset = (BigInteger)first * sceneRate.Denominator * numerator * MediaTime.FlicksPerSecond;
            _step = (BigInteger)sceneRate.Numerator * denominator * MediaTime.FlicksPerSecond;
            _divisor = sceneRate.Numerator * numerator;
        }
        else
        {
            // n / rate seconds after the start.
            _step = denominator * MediaTime.FlicksPerSecond;
            _divisor = numerator;
            Shift = start;
        }
    }

    // Whole flicks, added after the rounding.
    private MediaTime Shift { get; init; }

    /// <summary>The same frames in the time of a nested scene, which is this time plus <paramref name="by"/>.</summary>
    public ExportFrames Shifted(MediaTime by) => this with { Shift = Shift + by };

    /// <summary>The time of frame <paramref name="frame"/>.</summary>
    public MediaTime TimeOf(long frame)
    {
        ThrowIfRateIsUnusable();
        return new MediaTime((long)(RoundAwayFromZero(_offset + (frame * _step), _divisor) + Shift.Flicks));
    }

    /// <summary>The first frame whose time is not before <paramref name="time"/>.</summary>
    public long FirstFrameAtOrAfter(MediaTime time)
    {
        ThrowIfRateIsUnusable();
        // Rounding moves a time by half a flick at most, so no frame more than that before `time` reaches it.
        BigInteger halfFlickBefore = (2 * ((BigInteger)time.Flicks - Shift.Flicks)) - 1;
        long frame = (long)DivideRoundingUp((halfFlickBefore * _divisor) - (2 * _offset), 2 * _step);
        // Exactly half a flick before it is rounded away from zero, so below zero it is rounded down, short of `time`.
        return TimeOf(frame) < time ? frame + 1 : frame;
    }

    // Throws as MediaTime does for a rate that cannot time a frame.
    private void ThrowIfRateIsUnusable() => _ = MediaTime.FromFrames(0, _rate);

    private static BigInteger RoundAwayFromZero(BigInteger dividend, BigInteger divisor)
    {
        BigInteger quotient = BigInteger.DivRem(dividend, divisor, out BigInteger remainder);
        return BigInteger.Abs(remainder) * 2 >= divisor ? quotient + remainder.Sign : quotient;
    }

    private static BigInteger DivideRoundingUp(BigInteger dividend, BigInteger divisor)
    {
        BigInteger quotient = BigInteger.DivRem(dividend, divisor, out BigInteger remainder);
        return remainder > 0 ? quotient + 1 : quotient;
    }
}
