using System.Numerics;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Source;

namespace Beutl.Scripting;

/// <summary>The owner timeline, the evaluated, named parameters, and deterministic math helpers common to frame scripts.</summary>
public abstract class CSharpScriptGlobals(float progress, float duration, float time)
{
    // What the parameter readers below look in.
    internal IReadOnlyList<ScriptParameter.Resource> Parameters { get; init; } = [];

    // Set once the script has run and only its callbacks go on, in the middle of a frame that an exception would take away: it is
    // told of a parameter that is not there, whose reader then gives 0 or what stands for nothing.
    internal Action<string>? ReportMissing { get; set; }

    public float Time { get; } = time;

    public float Duration { get; } = duration;

    public float Progress { get; } = progress;

    // Get* rather than the bare type names, which would hide Color, Point and Image from the script: Color.FromRgb and
    // new Point(x, y) must keep working.
    public float GetNumber(string name) => Find<NumberScriptParameter.Resource>(name, "number")?.Value ?? 0;

    public Color GetColor(string name) => Find<ColorScriptParameter.Resource>(name, "color")?.Value ?? default;

    public Point GetPoint(string name) => Find<PointScriptParameter.Resource>(name, "point")?.Value ?? default;

    public bool GetFlag(string name) => Find<BooleanScriptParameter.Resource>(name, "boolean")?.Value ?? false;

    public string GetText(string name) => Find<TextScriptParameter.Resource>(name, "text")?.Value ?? string.Empty;

    public ImageSource.Resource? GetImage(string name) => Find<ImageScriptParameter.Resource>(name, "image")?.Value;

    private T? Find<T>(string name, string kind) where T : ScriptParameter.Resource
    {
        foreach (ScriptParameter.Resource parameter in Parameters)
        {
            if (parameter is T typed && typed.Name == name) return typed;
        }

        string message = $"No {kind} script parameter named '{name}' was found.";
        if (ReportMissing is not { } report) throw new ScriptParameterNotFoundException(message);

        report(message);
        return null;
    }

    public double PI => Math.PI;

    public T Sin<T>(T x) where T : ITrigonometricFunctions<T> => T.Sin(x);
    public T Cos<T>(T x) where T : ITrigonometricFunctions<T> => T.Cos(x);
    public T Tan<T>(T x) where T : ITrigonometricFunctions<T> => T.Tan(x);
    public T Asin<T>(T x) where T : ITrigonometricFunctions<T> => T.Asin(x);
    public T Acos<T>(T x) where T : ITrigonometricFunctions<T> => T.Acos(x);
    public T Atan<T>(T x) where T : ITrigonometricFunctions<T> => T.Atan(x);
    public T Atan2<T>(T y, T x) where T : IFloatingPointIeee754<T> => T.Atan2(y, x);
    public T Sinh<T>(T x) where T : IHyperbolicFunctions<T> => T.Sinh(x);
    public T Cosh<T>(T x) where T : IHyperbolicFunctions<T> => T.Cosh(x);
    public T Tanh<T>(T x) where T : IHyperbolicFunctions<T> => T.Tanh(x);
    public T Sqrt<T>(T x) where T : IRootFunctions<T> => T.Sqrt(x);
    public T Pow<T>(T x, T y) where T : IPowerFunctions<T> => T.Pow(x, y);
    public T Exp<T>(T x) where T : IExponentialFunctions<T> => T.Exp(x);
    public T Log<T>(T x) where T : ILogarithmicFunctions<T> => T.Log(x);
    public T Log10<T>(T x) where T : ILogarithmicFunctions<T> => T.Log10(x);
    public T Log2<T>(T x) where T : ILogarithmicFunctions<T> => T.Log2(x);
    public T Abs<T>(T x) where T : INumberBase<T> => T.Abs(x);
    public T Floor<T>(T x) where T : IFloatingPoint<T> => T.Floor(x);
    public T Ceil<T>(T x) where T : IFloatingPoint<T> => T.Ceiling(x);
    public T Round<T>(T x) where T : IFloatingPoint<T> => T.Round(x);
    public T Round<T>(T x, int digits) where T : IFloatingPoint<T> => T.Round(x, digits);
    public T Min<T>(T x, T y) where T : INumber<T> => T.Min(x, y);
    public T Max<T>(T x, T y) where T : INumber<T> => T.Max(x, y);
    public T Clamp<T>(T value, T min, T max) where T : INumber<T> => T.Clamp(value, min, max);
    public int Sign<T>(T x) where T : INumber<T> => T.Sign(x);
    public T Truncate<T>(T x) where T : IFloatingPointIeee754<T> => T.Truncate(x);

    public T Lerp<T>(T a, T b, T t) where T : IFloatingPointIeee754<T> => T.Lerp(a, b, t);

    public T InverseLerp<T>(T a, T b, T value) where T : IFloatingPointIeee754<T> => (value - a) / (b - a);

    public T Remap<T>(T value, T fromMin, T fromMax, T toMin, T toMax) where T : IFloatingPointIeee754<T>
    {
        T t = InverseLerp(fromMin, fromMax, value);
        return Lerp(toMin, toMax, t);
    }

    public T Smoothstep<T>(T edge0, T edge1, T x) where T : IFloatingPointIeee754<T>, INumber<T>
    {
        T t = Clamp((x - edge0) / (edge1 - edge0), T.Zero, T.One);
        return t * t * (T.CreateChecked(3) - T.CreateChecked(2) * t);
    }

    public T Radians<T>(T degrees) where T : IFloatingPointIeee754<T> => degrees * T.CreateChecked(Math.PI) / T.CreateChecked(180);

    public T Degrees<T>(T radians) where T : IFloatingPointIeee754<T> => radians * T.CreateChecked(180) / T.CreateChecked(Math.PI);

    public T Mod<T>(T x, T y) where T : IFloatingPointIeee754<T> => x - y * T.Floor(x / y);

    public T Frac<T>(T x) where T : IFloatingPointIeee754<T> => x - T.Floor(x);

    public double Random(int seed)
    {
        var rng = new Random(seed);
        return rng.NextDouble();
    }

    public double Random(int seed, double min, double max)
    {
        var rng = new Random(seed);
        return min + rng.NextDouble() * (max - min);
    }

    public double FrameRandom() => Random((int)(Time * 1000));

    public double FrameRandom(double min, double max) => Random((int)(Time * 1000), min, max);
}

/// <summary>A script reads a parameter that its owner does not have, as while either is still being written.</summary>
internal sealed class ScriptParameterNotFoundException(string message) : InvalidOperationException(message);
