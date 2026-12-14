using System.Numerics;
using Beutl.Composition;
using Beutl.Graphics;

namespace Beutl.Engine.Expressions;

public class ExpressionGlobals
{
    private readonly ExpressionContext _context;

    protected ExpressionContext Context => _context;

    public ExpressionGlobals(ExpressionContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        EngineObject? obj = (_context.CurrentProperty.GetOwnerObject() as IHierarchical)
            ?.FindHierarchicalParent<EngineObject>(includeSelf: true);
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

    /// <summary>Returns the measured local bounds of the drawable with <paramref name="objectId"/> at the current time.</summary>
    /// <remarks>
    /// The size is the drawable's intrinsic measured size (<c>Measure(Size.Infinity)</c> on a freshly built
    /// resource, disposed before returning), placed at (0, 0): alignment and user transforms are not applied,
    /// so <c>GetBounds(textId).Width + 40</c> sizes a backing shape to its text. A missing or non-drawable id,
    /// and a bounds reference that cycles back through an object already being measured, return
    /// <see cref="Rect.Empty"/> instead of failing or recursing.
    /// </remarks>
    public Rect GetBounds(Guid objectId) => GetBoundsAt(objectId, _context.Time);

    /// <summary>Returns the measured local bounds of a drawable at the owner's local <paramref name="time"/>, like <see cref="GetProperty{T}(Guid, string, double)"/>.</summary>
    public Rect GetBounds(Guid objectId, double time) => GetBoundsAt(objectId, MediaTime.FromSeconds(Start + time));

    /// <summary>Returns the measured local bounds of a drawable identified by its GUID text (a <c>"{id}.Property"</c> path's id is also accepted).</summary>
    public Rect GetBounds(string? objectId)
        => TryParseObjectId(objectId, out Guid id) ? GetBounds(id) : Rect.Empty;

    /// <summary>Returns the measured local bounds of a drawable identified by its GUID text at the owner's local <paramref name="time"/>.</summary>
    public Rect GetBounds(string? objectId, double time)
        => TryParseObjectId(objectId, out Guid id) ? GetBounds(id, time) : Rect.Empty;

    private Rect GetBoundsAt(Guid objectId, MediaTime time)
    {
        if (objectId == Guid.Empty || !_context.TryBeginBoundsEvaluation(objectId))
        {
            return Rect.Empty;
        }

        try
        {
            if (_context.PropertyLookup.FindById(objectId) is not Drawable drawable)
            {
                return Rect.Empty;
            }

            using Drawable.Resource resource = drawable.ToResource(CreateBoundsContext(time));
            Size size = resource.Measure(Size.Infinity);
            return new Rect(0, 0, Sanitize(size.Width), Sanitize(size.Height));
        }
        finally
        {
            _context.EndBoundsEvaluation(objectId);
        }
    }

    private CompositionContext CreateBoundsContext(MediaTime time)
    {
        // Clone the composition that began this evaluation so fonts, decoders and conditions survive;
        // the shared expression state rides along so property and bounds cycles keep terminating
        // across the resource boundary built here.
        CompositionContext context = _context.OriginContext is CompositionContext composition
            ? composition.WithTime(time)
            : new CompositionContext(time) { PreviewTimeRange = _context.PreviewTimeRange };
        context.SharedEvaluationState = _context.SharedState;
        return context;
    }

    private static bool TryParseObjectId(string? objectId, out Guid id)
    {
        id = default;
        if (string.IsNullOrWhiteSpace(objectId))
        {
            return false;
        }

        string trimmed = objectId.Trim();
        int dotIndex = trimmed.IndexOf('.');
        return Guid.TryParse(dotIndex >= 0 ? trimmed[..dotIndex] : trimmed, out id);
    }

    private static float Sanitize(float value) => float.IsFinite(value) ? MathF.Max(0, value) : 0;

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
