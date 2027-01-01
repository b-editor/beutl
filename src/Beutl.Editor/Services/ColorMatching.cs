using System.Numerics;
using Beutl.Graphics.Effects;
using Beutl.Media;

namespace Beutl.Editor.Services;

/// <summary>
/// What color grading does to a color to match it with another: the exposure in stops, and a gain that leaves the luminance of
/// a gray as it is. Both multiply linear light.
/// </summary>
internal readonly record struct ColorCorrection(float Exposure, Vector3 Gain)
{
    public static ColorCorrection None { get; } = new(0, Vector3.One);

    public Vector3 Multiplier => Gain * MathF.Pow(2, Exposure);

    public static ColorCorrection FromMultiplier(Vector3 multiplier)
    {
        float luminance = ColorMatching.Luminance(multiplier);
        return new ColorCorrection(MathF.Log2(luminance), multiplier / luminance);
    }

    // How much more red and blue than green, in stops.
    internal static ColorCorrection FromRatios(double exposure, double red, double blue)
    {
        var gain = new Vector3((float)Math.Pow(2, red), 1, (float)Math.Pow(2, blue));
        return new ColorCorrection((float)exposure, gain / ColorMatching.Luminance(gain));
    }

    internal (double Exposure, double Red, double Blue) ToRatios()
        => (Exposure, Math.Log2(Gain.X / Gain.Y), Math.Log2(Gain.Z / Gain.Y));
}

/// <summary>Finds how one picture gets the colors of another. Colors are linear sRGB, not premultiplied.</summary>
/// <remarks>
/// The color cast is found from the whole pictures, and how light they are only from places that show the same thing: what a
/// picture shows, and how much of it, says little about its light.
/// </remarks>
internal static class ColorMatching
{
    // The farthest that red and blue go from green, in stops.
    private const double MaxRatio = 3;

    // Below this a channel has nothing left that a gain could bring back.
    private const float MinChannelShare = 0.02f;

    public static float Luminance(Vector3 color) => Vector3.Dot(color, new Vector3(0.2126f, 0.7152f, 0.0722f));

    /// <summary>
    /// The gain that brings the mean color of what is neither dark, bright nor vivid in <paramref name="source"/> to that in
    /// <paramref name="reference"/>. It does not change how light the picture is.
    /// </summary>
    public static ColorCorrection MatchCast(ReadOnlySpan<Vector3> source, ReadOnlySpan<Vector3> reference)
    {
        if (source.IsEmpty || reference.IsEmpty) return ColorCorrection.None;

        (double targetA, double targetB) = MeanColor(reference, Vector3.One);
        double red = 0, blue = 0;
        for (int step = 0; step < 14; step++)
        {
            const double Delta = 1e-3;
            (double a, double b) = Miss(source, red, blue);
            if (Math.Abs(a) + Math.Abs(b) < 1e-6) break;

            (double redA, double redB) = Miss(source, red + Delta, blue);
            (double blueA, double blueB) = Miss(source, red, blue + Delta);
            double m11 = (redA - a) / Delta, m12 = (blueA - a) / Delta, m21 = (redB - b) / Delta, m22 = (blueB - b) / Delta;
            double determinant = (m11 * m22) - (m12 * m21);
            if (Math.Abs(determinant) < 1e-12) break;

            red = Math.Clamp(red - (((m22 * a) - (m12 * b)) / determinant), -MaxRatio, MaxRatio);
            blue = Math.Clamp(blue - (((m11 * b) - (m21 * a)) / determinant), -MaxRatio, MaxRatio);
        }

        return ColorCorrection.FromRatios(0, red, blue);

        (double A, double B) Miss(ReadOnlySpan<Vector3> colors, double redRatio, double blueRatio)
        {
            (double a, double b) = MeanColor(colors, ColorCorrection.FromRatios(0, redRatio, blueRatio).Gain);
            return (a - targetA, b - targetB);
        }
    }

    /// <summary>
    /// The correction that brings the first color of each of <paramref name="pairs"/> to the second one. Where they leave a
    /// choice, it stays with the color of <paramref name="prior"/>.
    /// </summary>
    public static ColorCorrection Match(IReadOnlyList<(Vector3 Source, Vector3 Reference)> pairs, ColorCorrection prior)
    {
        if (pairs.Count == 0) return prior;

        double share = 1 / Math.Sqrt(pairs.Count);
        Vector3[] targets = [.. pairs.Select(pair => ToLab(pair.Reference))];
        (double e, double r, double b) = prior.ToRatios();
        double[] origin = [e, r, b];
        // How strongly the exposure and the color are held where they were.
        double[] hold = [0.002, 0.05, 0.05];
        double[] current = [e, r, b];
        double[] residual = Residual(current);
        double damping = 0.01;
        for (int step = 0; step < 40; step++)
        {
            double[] next = [.. current.Zip(Step(current, residual, damping), static (value, change) => value + change)];
            for (int i = 1; i < 3; i++)
                next[i] = Math.Clamp(next[i], -MaxRatio * 2, MaxRatio * 2);
            double[] nextResidual = Residual(next);
            double before = SumOfSquares(residual), after = SumOfSquares(nextResidual);
            if (after < before)
            {
                (current, residual, damping) = (next, nextResidual, damping / 3);
                if (before - after < 1e-14) break;
            }
            else
            {
                damping *= 4;
                if (damping > 1e9) break;
            }
        }

        return ColorCorrection.FromRatios(current[0], current[1], current[2]);

        double[] Residual(double[] at)
        {
            Vector3 multiplier = ColorCorrection.FromRatios(at[0], at[1], at[2]).Multiplier;
            var result = new double[(targets.Length * 3) + 3];
            for (int i = 0; i < targets.Length; i++)
            {
                Vector3 miss = ToLab(pairs[i].Source * multiplier) - targets[i];
                (result[i * 3], result[(i * 3) + 1], result[(i * 3) + 2]) = (miss.X * share, miss.Y * share, miss.Z * share);
            }

            for (int i = 0; i < 3; i++)
                result[^(3 - i)] = (at[i] - origin[i]) * hold[i];
            return result;
        }

        // One damped step of least squares.
        double[] Step(double[] at, double[] from, double damp)
        {
            const double Delta = 1e-3;
            var slopes = new double[3][];
            for (int i = 0; i < 3; i++)
            {
                double[] moved = [.. at];
                moved[i] += Delta;
                slopes[i] = [.. Residual(moved).Zip(from, static (value, start) => (value - start) / Delta)];
            }

            var system = new double[3, 4];
            for (int i = 0; i < 3; i++)
            {
                for (int j = 0; j < 3; j++)
                {
                    system[i, j] = Dot(slopes[i], slopes[j]);
                    if (i == j) system[i, j] = (system[i, j] * (1 + damp)) + 1e-9;
                }

                system[i, 3] = -Dot(slopes[i], from);
            }

            return Solve(system);
        }
    }

    /// <summary>
    /// What <see cref="ColorGrading"/> makes of a color before its gain, which comes after the exposure, the lift and the gamma.
    /// </summary>
    public static Vector3 BeforeGain(Vector3 color, float exposure, Vector3 lift, Vector3 gamma)
    {
        color *= MathF.Pow(2, exposure);
        color = Vector3.Max(color + (lift * (Vector3.One - color)), Vector3.Zero);
        gamma = Vector3.Max(gamma, new Vector3(0.001f));
        return new Vector3(MathF.Pow(color.X, 1 / gamma.X), MathF.Pow(color.Y, 1 / gamma.Y), MathF.Pow(color.Z, 1 / gamma.Z));
    }

    /// <summary>The factors that make <paramref name="color"/> a gray of the same luminance.</summary>
    public static Vector3 Neutralize(Vector3 color)
    {
        float luminance = Luminance(color);
        if (!(luminance > 1e-5f)) return Vector3.One;

        return new Vector3(luminance) / Vector3.Max(color, new Vector3(luminance * MinChannelShare));
    }

    /// <summary>How different two colors look, in OKLab.</summary>
    public static float Distance(Vector3 left, Vector3 right) => Vector3.Distance(ToLab(left), ToLab(right));

    // OKLab of a color that may be brighter than white.
    private static Vector3 ToLab(Vector3 color)
    {
        color = Vector3.Max(color, Vector3.Zero);
        float l = MathF.Cbrt((0.4122214708f * color.X) + (0.5363325363f * color.Y) + (0.0514459929f * color.Z));
        float m = MathF.Cbrt((0.2119034982f * color.X) + (0.6806995451f * color.Y) + (0.1073969566f * color.Z));
        float s = MathF.Cbrt((0.0883024619f * color.X) + (0.2817188376f * color.Y) + (0.6299787005f * color.Z));
        return new Vector3(
            (0.2104542553f * l) + (0.793617785f * m) - (0.0040720468f * s),
            (1.9779984951f * l) - (2.428592205f * m) + (0.4505937099f * s),
            (0.0259040371f * l) + (0.7827717662f * m) - (0.808675766f * s));
    }

    private static (double A, double B) MeanColor(ReadOnlySpan<Vector3> colors, Vector3 gain)
    {
        double sum = 0, a = 0, b = 0;
        foreach (Vector3 color in colors)
        {
            Vector3 lab = ToLab(Vector3.Min(color * gain, Vector3.One));
            double chroma = (lab.Y * lab.Y) + (lab.Z * lab.Z);
            double weight = (Math.Max(0, 1 - (Math.Abs(lab.X - 0.55) / 0.45)) * Math.Exp(-chroma / 0.0144)) + 1e-4;
            sum += weight;
            a += weight * lab.Y;
            b += weight * lab.Z;
        }

        return (a / sum, b / sum);
    }

    private static double Dot(double[] left, double[] right) => left.Zip(right, static (l, r) => l * r).Sum();

    private static double SumOfSquares(double[] values) => values.Sum(static value => value * value);

    private static double[] Solve(double[,] system)
    {
        int size = system.GetLength(0);
        for (int column = 0; column < size; column++)
        {
            int pivot = column;
            for (int row = column + 1; row < size; row++)
            {
                if (Math.Abs(system[row, column]) > Math.Abs(system[pivot, column])) pivot = row;
            }

            for (int k = 0; k <= size; k++)
                (system[column, k], system[pivot, k]) = (system[pivot, k], system[column, k]);

            for (int row = 0; row < size; row++)
            {
                if (row == column) continue;

                double factor = system[row, column] / system[column, column];
                for (int k = column; k <= size; k++)
                    system[row, k] -= factor * system[column, k];
            }
        }

        var result = new double[size];
        for (int i = 0; i < size; i++)
            result[i] = system[i, size] / system[i, i];
        return result;
    }
}
