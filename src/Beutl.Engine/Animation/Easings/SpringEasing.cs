using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Animation.Easings;

/// <summary>
/// An easing driven by a damped harmonic oscillator: a mass-spring-damper system
/// that starts at 0 with <see cref="InitialVelocity"/> and settles at 1.
/// Progress is the elapsed time in the spring's own units, so an underdamped
/// spring (damping below the critical value <c>2 * sqrt(Mass * Stiffness)</c>)
/// overshoots 1 and oscillates while it settles, a critically damped spring
/// reaches 1 as fast as possible without overshooting, and an overdamped
/// spring approaches 1 slowly without overshooting.
/// </summary>
[Display(Name = nameof(GraphicsStrings.SpringEasing), ResourceType = typeof(GraphicsStrings))]
public sealed class SpringEasing : Easing
{
    public const float DefaultMass = 1f;
    public const float DefaultStiffness = 100f;
    public const float DefaultDamping = 10f;
    public const float DefaultInitialVelocity = 0f;

    // |zeta - 1| below this is treated as critically damped: the underdamped and
    // overdamped closed forms both approach the critical one there, but lose
    // precision to cancellation (a tiny damped frequency or root split).
    private const double CriticalDampingEpsilon = 1e-8;

    private float _mass = DefaultMass;
    private float _stiffness = DefaultStiffness;
    private float _damping = DefaultDamping;
    private float _initialVelocity = DefaultInitialVelocity;

    public SpringEasing()
    {
    }

    public SpringEasing(float mass, float stiffness, float damping, float initialVelocity = DefaultInitialVelocity)
    {
        Mass = mass;
        Stiffness = stiffness;
        Damping = damping;
        InitialVelocity = initialVelocity;
    }

    public event EventHandler? Changed;

    /// <summary>The mass of the spring. Must be a positive finite number.</summary>
    public float Mass
    {
        get => _mass;
        set
        {
            _mass = RequirePositiveFinite(value, nameof(Mass));
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The spring constant pulling the value towards 1. Must be a positive finite number.</summary>
    public float Stiffness
    {
        get => _stiffness;
        set
        {
            _stiffness = RequirePositiveFinite(value, nameof(Stiffness));
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// The damping coefficient resisting motion. Must be a finite number greater
    /// than or equal to 0; 0 leaves the spring undamped.
    /// </summary>
    public float Damping
    {
        get => _damping;
        set
        {
            if (!float.IsFinite(value) || value < 0)
                throw new ArgumentException("Damping must be a finite number greater than or equal to 0.", nameof(Damping));

            _damping = value;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The velocity at progress 0, in units of the eased value per unit of progress time.</summary>
    public float InitialVelocity
    {
        get => _initialVelocity;
        set
        {
            if (!float.IsFinite(value))
                throw new ArgumentException("InitialVelocity must be a finite number.", nameof(InitialVelocity));

            _initialVelocity = value;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    // A new easing with the same physics parameters.
    internal SpringEasing Copy() => new(Mass, Stiffness, Damping, InitialVelocity);

    public override bool TryGetOutputRange(out float minimum, out float maximum)
    {
        // The closed forms are sums of terms each bounded by the coefficients
        // below (the exponentials are at most 1 for progress in [0, 1] because
        // every parameter is validated non-negative), so 1 +/- bound contains
        // every output. Bounds that a float cannot represent are not reported,
        // as with SplineEasing's overflowing coefficients.
        if (!TryGetDisplacementBound(out double bound))
        {
            minimum = default;
            maximum = default;
            return false;
        }

        // Widen slightly so casting the double bounds to float cannot round the
        // range inwards past a value Ease can return.
        bound = bound * (1 + 1e-6) + 1e-6;
        double lower = 1 - bound;
        double upper = 1 + bound;
        if (lower < -float.MaxValue || upper > float.MaxValue)
        {
            minimum = default;
            maximum = default;
            return false;
        }

        minimum = (float)lower;
        maximum = (float)upper;
        return true;
    }

    public override float Ease(float progress)
    {
        // NaN fails every comparison, so !(progress > 0) also maps it to the start.
        if (!(progress > 0f))
            return 0f;
        if (progress >= 1f)
            return 1f;

        double result = 1 + EvaluateDisplacement(progress);
        if (double.IsNaN(result))
            return 1f;
        if (result > float.MaxValue)
            return float.MaxValue;
        if (result < -float.MaxValue)
            return -float.MaxValue;

        return (float)result;
    }

    // y(t) for y = x - 1 with y(0) = -1 and y'(0) = InitialVelocity, where x solves
    // Mass*x'' + Damping*x' + Stiffness*(x - 1) = 0. Computed in double and
    // formulated through alpha = Damping / (2*Mass) and omega = sqrt(Stiffness/Mass)
    // so that the under/overdamped split never squares an unbounded damping ratio.
    private double EvaluateDisplacement(double t)
    {
        double mass = Mass;
        double velocity = InitialVelocity;
        double alpha = Damping / (2 * mass);
        double omega = Math.Sqrt(Stiffness / mass);

        double scale = Math.Max(alpha, omega);
        if (Math.Abs(alpha - omega) <= CriticalDampingEpsilon * scale)
        {
            // Critically damped: y = e^{-alpha*t} * (y0 + (v0 + alpha*y0) * t).
            double envelope = Math.Exp(-alpha * t);
            if (envelope == 0)
                return 0;
            return envelope * (-1 + (velocity - alpha) * t);
        }

        if (alpha < omega)
        {
            // Underdamped: y = e^{-alpha*t} * (y0*cos(wd*t) + ((v0 + alpha*y0) / wd) * sin(wd*t)).
            double envelope = Math.Exp(-alpha * t);
            if (envelope == 0)
                return 0;
            double dampedFrequency = Math.Sqrt((omega - alpha) * (omega + alpha));
            double phase = dampedFrequency * t;
            return envelope * (-Math.Cos(phase) + (velocity - alpha) / dampedFrequency * Math.Sin(phase));
        }

        // Overdamped: y = A*e^{r1*t} + B*e^{r2*t} with r1, r2 the (negative) roots.
        // r1 = -omega^2 / (alpha + beta) avoids cancelling alpha - beta when the
        // roots nearly coincide; a vanishing exponential contributes nothing even
        // if its coefficient overflowed.
        double rootSpread = Math.Sqrt((alpha - omega) * (alpha + omega));
        double r1 = -(omega * omega) / (alpha + rootSpread);
        double r2 = -(alpha + rootSpread);
        double a = (velocity + r2) / (r1 - r2);
        double b = -1 - a;
        return Term(a, Math.Exp(r1 * t)) + Term(b, Math.Exp(r2 * t));
    }

    private bool TryGetDisplacementBound(out double bound)
    {
        double mass = Mass;
        double velocity = InitialVelocity;
        double alpha = Damping / (2 * mass);
        double omega = Math.Sqrt(Stiffness / mass);

        double scale = Math.Max(alpha, omega);
        if (Math.Abs(alpha - omega) <= CriticalDampingEpsilon * scale)
        {
            // e^{-alpha*t} <= 1 and t <= 1 on the eased interval.
            bound = 1 + Math.Abs(velocity - alpha);
        }
        else if (alpha < omega)
        {
            double dampedFrequency = Math.Sqrt((omega - alpha) * (omega + alpha));
            bound = 1 + Math.Abs(velocity - alpha) / dampedFrequency;
        }
        else
        {
            double rootSpread = Math.Sqrt((alpha - omega) * (alpha + omega));
            double r1 = -(omega * omega) / (alpha + rootSpread);
            double r2 = -(alpha + rootSpread);
            double a = (velocity + r2) / (r1 - r2);
            bound = Math.Abs(a) + Math.Abs(-1 - a);
        }

        if (!double.IsFinite(bound))
        {
            bound = default;
            return false;
        }

        return true;
    }

    private static double Term(double coefficient, double exponential)
        => exponential == 0 ? 0 : coefficient * exponential;

    private static float RequirePositiveFinite(float value, string propertyName)
    {
        if (!float.IsFinite(value) || value <= 0)
            throw new ArgumentException($"{propertyName} must be a positive finite number.", propertyName);

        return value;
    }
}
