using System.Numerics;

namespace Beutl.Animation;

public static class NumericOffset
{
    public static T Add<T>(T value, T from, T to)
        where T : INumber<T>
    {
        try
        {
            return checked(value + checked(to - from));
        }
        catch (OverflowException)
        {
            // Widen integer deltas so unsigned components can move down and saturate at their limits.
            if (T.IsInteger(value) && T.IsInteger(from) && T.IsInteger(to))
                return T.CreateSaturating(
                    BigInteger.CreateChecked(value) + BigInteger.CreateChecked(to) - BigInteger.CreateChecked(from)
                );
            return T.CreateSaturating(
                double.CreateChecked(value) + (double.CreateChecked(to) - double.CreateChecked(from))
            );
        }
    }

    internal static T AddScaled<T>(T value, T from, T to, double scale)
        where T : INumber<T>
    {
        // Keep integral cycle offsets exact even when the values exceed double's integer precision.
        if (double.IsInteger(scale) && T.IsInteger(value) && T.IsInteger(from) && T.IsInteger(to))
        {
            return T.CreateSaturating(
                BigInteger.CreateChecked(value)
                    + (BigInteger.CreateChecked(to) - BigInteger.CreateChecked(from)) * new BigInteger(scale)
            );
        }

        // An integer type (one that truncates 0.5 to zero) keeps its value exact and rounds the sum half to even,
        // as the integer animators' Math.Round does.
        if (T.IsZero(T.CreateTruncating(0.5)))
        {
            double offset = double.CreateChecked(BigInteger.CreateChecked(to) - BigInteger.CreateChecked(from)) * scale;
            return AddRounded(value, offset);
        }

        // A decimal scales in its own arithmetic to keep its digits, and saturates on overflow.
        if (typeof(T) == typeof(decimal))
        {
            try
            {
                return checked(value + checked(to - from) * T.CreateChecked(scale));
            }
            catch (OverflowException)
            {
                // Saturated below.
            }
        }

        // Binary floating point widens to double, so an intermediate difference does not overflow to infinity.
        return T.CreateSaturating(
            double.CreateChecked(value) + (double.CreateChecked(to) - double.CreateChecked(from)) * scale
        );
    }

    internal static T AddFractional<T>(T value, double offset)
        where T : INumber<T>
    {
        if (T.IsZero(T.CreateTruncating(0.5)))
            return AddRounded(value, offset);

        if (typeof(T) == typeof(decimal))
        {
            try
            {
                return checked(value + T.CreateChecked(offset));
            }
            catch (OverflowException)
            {
                // Saturated below.
            }
        }

        return T.CreateSaturating(double.CreateChecked(value) + offset);
    }

    private static T AddRounded<T>(T value, double offset)
        where T : INumber<T>
    {
        if (!double.IsFinite(offset))
            return T.CreateSaturating(offset);

        double whole = Math.Floor(offset);
        double fraction = offset - whole;
        BigInteger sum = BigInteger.CreateChecked(value) + new BigInteger(whole);
        if (fraction > 0.5 || (fraction == 0.5 && !sum.IsEven))
            sum += 1;
        return T.CreateSaturating(sum);
    }
}
