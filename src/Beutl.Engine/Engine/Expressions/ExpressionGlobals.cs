using System.Collections.Frozen;
using System.Numerics;
using Beutl.Animation.Easings;

namespace Beutl.Engine.Expressions;

public class ExpressionGlobals
{
    // Every easing by the name keyframes take, such as CubicEaseOut, built on the first Ease call.
    private static readonly Lazy<FrozenDictionary<string, Easing>> s_easings = new(CreateEasings);

    private readonly ExpressionContext _context;

    protected ExpressionContext Context => _context;

    public ExpressionGlobals(ExpressionContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        EngineObject? obj = (
            _context.CurrentProperty.GetOwnerObject() as IHierarchical
        )?.FindHierarchicalParent<EngineObject>(includeSelf: true);
        var preview = context.GetPreviewTimeRange(obj);
        Start = (preview?.Start ?? obj?.TimeRange.Value.Start ?? MediaTime.Zero).ToSeconds();
        Duration = (preview?.Duration ?? obj?.TimeRange.Value.Duration ?? MediaTime.Zero).ToSeconds();
        Time = _context.Time.ToSeconds() - Start;
    }

    public double Time { get; }

    public double Start { get; }

    public double Duration { get; }

    public double Progress => Duration > 0 ? (double)Time / Duration : 0;

    public double PI => Math.PI;

    public T GetProperty<T>(string path)
    {
        if (_context.TryGetPropertyValue<T>(path, out var value))
        {
            return value!;
        }
        return default!;
    }

    public T GetProperty<T>(Guid objectId, string propertyName)
    {
        if (_context.TryGetPropertyValue<T>(objectId, propertyName, out var value))
        {
            return value!;
        }
        return default!;
    }

    public T GetProperty<T>(string path, double time)
    {
        var context = _context.WithTime(MediaTime.FromSeconds(Start + time));
        if (context.TryGetPropertyValue<T>(path, out var value))
        {
            return value!;
        }
        return default!;
    }

    public T GetProperty<T>(Guid objectId, string propertyName, double time)
    {
        var context = _context.WithTime(MediaTime.FromSeconds(Start + time));
        if (context.TryGetPropertyValue<T>(objectId, propertyName, out var value))
        {
            return value!;
        }
        return default!;
    }

    public T Sin<T>(T x)
        where T : ITrigonometricFunctions<T> => T.Sin(x);

    public T Cos<T>(T x)
        where T : ITrigonometricFunctions<T> => T.Cos(x);

    public T Tan<T>(T x)
        where T : ITrigonometricFunctions<T> => T.Tan(x);

    public T Asin<T>(T x)
        where T : ITrigonometricFunctions<T> => T.Asin(x);

    public T Acos<T>(T x)
        where T : ITrigonometricFunctions<T> => T.Acos(x);

    public T Atan<T>(T x)
        where T : ITrigonometricFunctions<T> => T.Atan(x);

    public T Atan2<T>(T y, T x)
        where T : IFloatingPointIeee754<T> => T.Atan2(y, x);

    public T Sinh<T>(T x)
        where T : IHyperbolicFunctions<T> => T.Sinh(x);

    public T Cosh<T>(T x)
        where T : IHyperbolicFunctions<T> => T.Cosh(x);

    public T Tanh<T>(T x)
        where T : IHyperbolicFunctions<T> => T.Tanh(x);

    public T Sqrt<T>(T x)
        where T : IRootFunctions<T> => T.Sqrt(x);

    public T Pow<T>(T x, T y)
        where T : IPowerFunctions<T> => T.Pow(x, y);

    public T Exp<T>(T x)
        where T : IExponentialFunctions<T> => T.Exp(x);

    public T Log<T>(T x)
        where T : ILogarithmicFunctions<T> => T.Log(x);

    public T Log10<T>(T x)
        where T : ILogarithmicFunctions<T> => T.Log10(x);

    public T Log2<T>(T x)
        where T : ILogarithmicFunctions<T> => T.Log2(x);

    public T Abs<T>(T x)
        where T : INumberBase<T> => T.Abs(x);

    public T Floor<T>(T x)
        where T : IFloatingPoint<T> => T.Floor(x);

    public T Ceil<T>(T x)
        where T : IFloatingPoint<T> => T.Ceiling(x);

    public T Round<T>(T x)
        where T : IFloatingPoint<T> => T.Round(x);

    public T Round<T>(T x, int digits)
        where T : IFloatingPoint<T> => T.Round(x, digits);

    public T Min<T>(T x, T y)
        where T : INumber<T> => T.Min(x, y);

    public T Max<T>(T x, T y)
        where T : INumber<T> => T.Max(x, y);

    public T Clamp<T>(T value, T min, T max)
        where T : INumber<T> => T.Clamp(value, min, max);

    public int Sign<T>(T x)
        where T : INumber<T> => T.Sign(x);

    public T Truncate<T>(T x)
        where T : IFloatingPointIeee754<T> => T.Truncate(x);

    public T Lerp<T>(T a, T b, T t)
        where T : IFloatingPointIeee754<T> => T.Lerp(a, b, t);

    public T InverseLerp<T>(T a, T b, T value)
        where T : IFloatingPointIeee754<T> => (value - a) / (b - a);

    public T Remap<T>(T value, T fromMin, T fromMax, T toMin, T toMax)
        where T : IFloatingPointIeee754<T>
    {
        T t = InverseLerp(fromMin, fromMax, value);
        return Lerp(toMin, toMax, t);
    }

    public T Smoothstep<T>(T edge0, T edge1, T x)
        where T : IFloatingPointIeee754<T>, INumber<T>
    {
        T t = Clamp((x - edge0) / (edge1 - edge0), T.Zero, T.One);
        return t * t * (T.CreateChecked(3) - T.CreateChecked(2) * t);
    }

    public T Radians<T>(T degrees)
        where T : IFloatingPointIeee754<T> => degrees * T.CreateChecked(Math.PI) / T.CreateChecked(180);

    public T Degrees<T>(T radians)
        where T : IFloatingPointIeee754<T> => radians * T.CreateChecked(180) / T.CreateChecked(Math.PI);

    public T Mod<T>(T x, T y)
        where T : IFloatingPointIeee754<T> => x - y * T.Floor(x / y);

    public T Frac<T>(T x)
        where T : IFloatingPointIeee754<T> => x - T.Floor(x);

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

    /// <summary>Returns a smooth, deterministic offset sampled at the owner's local time.</summary>
    /// <param name="frequency">The number of wiggles per second.</param>
    /// <param name="amplitude">The scale of the offset. Its absolute value bounds the result.</param>
    /// <param name="octaves">The number of noise layers, up to 16.</param>
    /// <param name="seed">An optional seed. The property's identity supplies the default.</param>
    public double Wiggle(double frequency, double amplitude, int octaves = 1, int? seed = null)
    {
        if (!double.IsFinite(frequency) || !double.IsFinite(amplitude))
            return double.NaN;
        if (amplitude == 0 || octaves <= 0)
            return 0;

        return WiggleNoise.Sample(Time * frequency, octaves, GetWiggleSeed(seed)) * amplitude;
    }

    /// <summary>Returns the position of a spring released from 0 toward 1, <paramref name="t"/> seconds after its release.</summary>
    /// <param name="t">The seconds since the release. At or before 0 the result is 0.</param>
    /// <param name="mass">The mass, greater than 0.</param>
    /// <param name="stiffness">The stiffness, greater than 0.</param>
    /// <param name="damping">The damping, 0 or more. Below 2 * Sqrt(stiffness * mass) the spring overshoots before it settles.</param>
    /// <param name="initialVelocity">The velocity at the release, in distances from 0 to 1 per second.</param>
    /// <returns>The oscillator that <see cref="SpringEasing"/> follows with the same parameters, where a keyframe segment
    /// counts as one second. Unlike the easing, nothing pulls it to exactly 1 at a set time.</returns>
    /// <exception cref="ExpressionException">A parameter is out of range.</exception>
    public double Spring(
        double t,
        double mass = SpringEasing.DefaultMass,
        double stiffness = SpringEasing.DefaultStiffness,
        double damping = SpringEasing.DefaultDamping,
        double initialVelocity = SpringEasing.DefaultInitialVelocity
    )
    {
        if (
            !(
                double.IsFinite(mass)
                && mass > 0
                && double.IsFinite(stiffness)
                && stiffness > 0
                && double.IsFinite(damping)
                && damping >= 0
                && double.IsFinite(initialVelocity)
            )
        )
        {
            throw new ExpressionException(
                "Spring needs a mass and a stiffness above 0, a damping of 0 or more, and a finite initial velocity."
            );
        }

        if (double.IsNaN(t))
            return double.NaN;
        if (t <= 0)
            return 0;
        if (double.IsPositiveInfinity(t))
            return 1;

        return SpringEasing.TryOscillate(mass, stiffness, damping, initialVelocity, t, out double value)
            ? value
            : double.NaN;
    }

    /// <summary>Returns what an easing gives at <paramref name="x"/>, as a keyframe segment with that easing does.</summary>
    /// <param name="name">The easing's name as keyframes take it, such as CubicEaseOut or SineEaseInOut. Case does not count.</param>
    /// <param name="x">The progress through the segment, clamped to 0 to 1.</param>
    /// <exception cref="ExpressionException">No easing has the name.</exception>
    public double Ease(string name, double x)
    {
        if (name is null || !s_easings.Value.TryGetValue(name.Trim(), out Easing? easing))
        {
            throw new ExpressionException(
                $"'{name}' is not an easing. Use a name that keyframes take, such as CubicEaseOut, SineEaseInOut or LinearEasing."
            );
        }

        if (double.IsNaN(x))
            return double.NaN;

        return easing.Ease((float)Math.Clamp(x, 0d, 1d));
    }

    /// <summary>Returns the time of the scene marker named <paramref name="name"/>, on the same clock as <see cref="Time"/>.</summary>
    /// <remarks><c>Time - Marker("hit")</c> counts the seconds since the marker, so a motion written with it follows the marker
    /// when it moves. With several markers of that name, the earliest counts.</remarks>
    /// <exception cref="ExpressionException">The property is not in a scene, or no marker of the scene has the name.</exception>
    public double Marker(string name)
    {
        IMarkerSource? source = (
            Context.CurrentProperty.GetOwnerObject() as IHierarchical
        )?.FindHierarchicalParent<IMarkerSource>(includeSelf: true);
        if (source is null)
            throw new ExpressionException("Marker reads the markers of a scene, and this property is not in a scene.");

        if (name is null || !source.TryGetMarkerTime(name, out MediaTime time))
            throw new ExpressionException($"The scene has no marker named '{name}'.");

        return time.ToSeconds() - Start;
    }

    /// <summary>Returns the time of beat <paramref name="n"/> on the scene's beat grid, on the same clock as <see cref="Time"/>.</summary>
    /// <remarks>Beat 0 lies at the scene's BeatOffset and each beat lasts 60 / Bpm seconds. <paramref name="n"/> may be
    /// fractional, so <c>Beat(2.5)</c> lies halfway between beats 2 and 3, and <c>Time - Beat(8)</c> counts the seconds
    /// since beat 8. A motion written with it follows a new tempo or offset.</remarks>
    /// <exception cref="ExpressionException">The property is not in a scene.</exception>
    public double Beat(double n)
    {
        IBeatGridSource? source = (
            Context.CurrentProperty.GetOwnerObject() as IHierarchical
        )?.FindHierarchicalParent<IBeatGridSource>(includeSelf: true);
        if (source is null)
            throw new ExpressionException("Beat reads the beat grid of a scene, and this property is not in a scene.");

        if (double.IsNaN(n) || !source.TryGetBeatTime(n, out MediaTime time))
            return double.NaN;

        return time.ToSeconds() - Start;
    }

    private static FrozenDictionary<string, Easing> CreateEasings()
    {
        // The same names the agent toolkit takes for keyframes: every concrete easing type, by its name.
        var easings = new Dictionary<string, Easing>(StringComparer.OrdinalIgnoreCase);
        foreach (Type type in typeof(Easing).Assembly.GetTypes())
        {
            if (
                type.IsAbstract
                || !typeof(Easing).IsAssignableFrom(type)
                || type.GetConstructor(Type.EmptyTypes) is null
            )
                continue;

            easings[type.Name] = (Easing)Activator.CreateInstance(type)!;
        }

        return easings.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private protected ulong GetWiggleSeed(int? seed)
    {
        if (seed is int explicitSeed)
            return unchecked((ulong)explicitSeed);

        IProperty property = Context.CurrentProperty;
        Guid ownerId = property.GetOwnerObject()?.Id.Value ?? Guid.Empty;
        string name;
        try
        {
            name = property.Name;
        }
        catch (InvalidOperationException)
        {
            // Properties created outside an object may not have been assigned a name yet.
            name = string.Empty;
        }

        return WiggleNoise.CreateSeed(ownerId, name);
    }
}
