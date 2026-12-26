using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using Beutl.Language;

namespace Beutl.Animation.Easings;

/// <summary>
/// An easing that follows a damped harmonic oscillator answering the step to the target value:
/// <c>Mass * x'' + Damping * x' + Stiffness * (x - 1) = 0</c> with <c>x(0) = 0</c> and
/// <c>x'(0) = InitialVelocity</c>, evaluated over progress in [0, 1] as one nominal second.
/// Progress 1 is settled smoothly to exactly 1, so the curve meets the next segment without a jump;
/// the blend that settles it has zero slope at progress 1, adding no velocity of its own there.
/// </summary>
[Display(Name = nameof(GraphicsStrings.SpringEasing), ResourceType = typeof(GraphicsStrings))]
public sealed class SpringEasing : Easing
{
    public const float DefaultMass = 1.0f;
    public const float DefaultStiffness = 100.0f;
    public const float DefaultDamping = 10.0f;
    public const float DefaultInitialVelocity = 0.0f;

    // Evaluations use one immutable set of parameters, swapped whole so that a reader never
    // sees one parameter from before an edit and another from after it.
    private SpringState _state;
    private readonly object _writeLock = new();

    public SpringEasing()
        : this(DefaultMass, DefaultStiffness, DefaultDamping, DefaultInitialVelocity) { }

    public SpringEasing(float mass, float stiffness, float damping, float initialVelocity = DefaultInitialVelocity)
    {
        Validate(mass, stiffness, damping, initialVelocity);
        _state = new SpringState(mass, stiffness, damping, initialVelocity);
    }

    public float Mass
    {
        get => Volatile.Read(ref _state).Mass;
        set => SetState(state => state with { Mass = ValidateMass(value) });
    }

    public float Stiffness
    {
        get => Volatile.Read(ref _state).Stiffness;
        set => SetState(state => state with { Stiffness = ValidateStiffness(value) });
    }

    public float Damping
    {
        get => Volatile.Read(ref _state).Damping;
        set => SetState(state => state with { Damping = ValidateDamping(value) });
    }

    public float InitialVelocity
    {
        get => Volatile.Read(ref _state).InitialVelocity;
        set => SetState(state => state with { InitialVelocity = ValidateFinite(value, nameof(InitialVelocity)) });
    }

    private static readonly string[] s_parameterNames =
    [
        nameof(Mass),
        nameof(Stiffness),
        nameof(Damping),
        nameof(InitialVelocity),
    ];

    [JsonIgnore]
    public override IReadOnlyList<string> ParameterNames => s_parameterNames;

    public override bool TryGetParameter(string name, out float value)
    {
        SpringState state = Volatile.Read(ref _state);
        switch (name)
        {
            case nameof(Mass):
                value = state.Mass;
                return true;
            case nameof(Stiffness):
                value = state.Stiffness;
                return true;
            case nameof(Damping):
                value = state.Damping;
                return true;
            case nameof(InitialVelocity):
                value = state.InitialVelocity;
                return true;
            default:
                value = default;
                return false;
        }
    }

    public override bool TrySetParameter(string name, float value)
    {
        switch (name)
        {
            case nameof(Mass):
                Mass = value;
                return true;
            case nameof(Stiffness):
                Stiffness = value;
                return true;
            case nameof(Damping):
                Damping = value;
                return true;
            case nameof(InitialVelocity):
                InitialVelocity = value;
                return true;
            default:
                return false;
        }
    }

    public override Easing Copy()
    {
        SpringState state = Volatile.Read(ref _state);
        return new SpringEasing(state.Mass, state.Stiffness, state.Damping, state.InitialVelocity);
    }

    public override bool ValuesEqual(Easing? other) =>
        other is SpringEasing spring && Snapshot().Equals(spring.Snapshot());

    internal SpringState Snapshot() => Volatile.Read(ref _state);

    internal override bool TrySerializeParameters(JsonObject target)
    {
        SpringState state = Volatile.Read(ref _state);
        target[nameof(Mass)] = state.Mass;
        target[nameof(Stiffness)] = state.Stiffness;
        target[nameof(Damping)] = state.Damping;
        target[nameof(InitialVelocity)] = state.InitialVelocity;
        return true;
    }

    internal override bool TryReadParameters(JsonObject source)
    {
        SpringState current = Volatile.Read(ref _state);
        if (
            !TryReadParameter(source, nameof(Mass), current.Mass, out float mass)
            || !TryReadParameter(source, nameof(Stiffness), current.Stiffness, out float stiffness)
            || !TryReadParameter(source, nameof(Damping), current.Damping, out float damping)
            || !TryReadParameter(source, nameof(InitialVelocity), current.InitialVelocity, out float initialVelocity)
            || !IsValid(mass, stiffness, damping, initialVelocity)
        )
        {
            return false;
        }

        lock (_writeLock)
        {
            Volatile.Write(ref _state, new SpringState(mass, stiffness, damping, initialVelocity));
        }

        OnChanged();
        return true;
    }

    private static bool TryReadParameter(JsonObject source, string name, float fallback, out float result)
    {
        result = fallback;
        if (!source.TryGetPropertyValue(name, out JsonNode? node))
            return true;
        return TryReadNumber(node, out result);
    }

    /// <summary>Whether the four parameters describe a spring that can be evaluated.</summary>
    public static bool IsValid(float mass, float stiffness, float damping, float initialVelocity) =>
        float.IsFinite(mass)
        && mass > 0
        && float.IsFinite(stiffness)
        && stiffness > 0
        && float.IsFinite(damping)
        && damping >= 0
        && float.IsFinite(initialVelocity);

    private static void Validate(float mass, float stiffness, float damping, float initialVelocity)
    {
        ValidateMass(mass);
        ValidateStiffness(stiffness);
        ValidateDamping(damping);
        ValidateFinite(initialVelocity, nameof(InitialVelocity));
    }

    private static float ValidateMass(float value)
    {
        if (!float.IsFinite(value) || value <= 0)
            throw new ArgumentOutOfRangeException(nameof(Mass), value, "Mass must be a finite number greater than 0.");
        return value;
    }

    private static float ValidateStiffness(float value)
    {
        if (!float.IsFinite(value) || value <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(Stiffness),
                value,
                "Stiffness must be a finite number greater than 0."
            );
        return value;
    }

    private static float ValidateDamping(float value)
    {
        if (!float.IsFinite(value) || value < 0)
            throw new ArgumentOutOfRangeException(
                nameof(Damping),
                value,
                "Damping must be a finite number of 0 or more."
            );
        return value;
    }

    private static float ValidateFinite(float value, string name)
    {
        if (!float.IsFinite(value))
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be a finite number.");
        return value;
    }

    private void SetState(Func<SpringState, SpringState> update)
    {
        lock (_writeLock)
        {
            Volatile.Write(ref _state, update(Volatile.Read(ref _state)));
        }

        OnChanged();
    }

    [JsonIgnore]
    public override int IntegrationPanels
    {
        get
        {
            SpringState state = Volatile.Read(ref _state);
            double omega = Math.Sqrt(state.Stiffness / (double)state.Mass);
            if (!double.IsFinite(omega))
                return 512;
            // About eight panels per oscillation, so an adaptive rule cannot step over a peak.
            double panels = Math.Ceiling(omega / (2d * Math.PI) * 8d);
            return int.Clamp((int)panels, 1, 512);
        }
    }

    public override bool TryGetOutputRange(out float minimum, out float maximum)
    {
        SpringState state = Volatile.Read(ref _state);
        if (
            !TryGetOscillatorRange(state, out double oscillatorMin, out double oscillatorMax)
            || !TryOscillate(state, 1d, out double settled)
        )
        {
            minimum = default;
            maximum = default;
            return false;
        }

        // Ease adds (1 - settled) * smootherstep(progress), whose factor stays in [0, 1].
        double blend = 1d - settled;
        double low = Math.Min(oscillatorMin + Math.Min(0, blend), 0d);
        double high = Math.Max(oscillatorMax + Math.Max(0, blend), 1d);
        if (!double.IsFinite(low) || !double.IsFinite(high) || low < -float.MaxValue || high > float.MaxValue)
        {
            minimum = default;
            maximum = default;
            return false;
        }

        minimum = (float)low;
        maximum = (float)high;
        return true;
    }

    public override float Ease(float progress)
    {
        if (progress <= 0f)
            return 0f;
        if (progress >= 1f)
            return 1f;

        SpringState state = Volatile.Read(ref _state);
        if (!TryOscillate(state, progress, out double value) || !TryOscillate(state, 1d, out double settled))
            return float.NaN;

        double error = Smootherstep(progress);
        double eased = value + (1d - settled) * error;
        return (float)eased;
    }

    // The step response of the oscillator at time t (progress as one nominal second).
    private static bool TryOscillate(SpringState state, double t, out double value) =>
        TryOscillate(state.Mass, state.Stiffness, state.Damping, state.InitialVelocity, t, out value);

    // The same response for any parameters that IsValid accepts, t in seconds. Expressions call it as Spring.
    internal static bool TryOscillate(
        double mass,
        double stiffness,
        double damping,
        double initialVelocity,
        double t,
        out double value
    )
    {
        double omega = Math.Sqrt(stiffness / mass);
        double zeta = damping / (2d * Math.Sqrt(stiffness * mass));
        double velocity = initialVelocity;
        if (!double.IsFinite(omega) || !double.IsFinite(zeta) || !double.IsFinite(velocity))
        {
            value = double.NaN;
            return false;
        }

        double alpha = zeta * omega;
        if (Math.Abs(zeta - 1d) <= 1e-4)
        {
            // Critically damped (and its neighbourhood, where the general forms cancel).
            double coefficient = velocity - omega;
            value = 1d + Math.Exp(-omega * t) * (-1d + coefficient * t);
        }
        else if (zeta < 1d)
        {
            double dampedOmega = omega * Math.Sqrt(1d - zeta * zeta);
            double sine = (velocity - alpha) / dampedOmega;
            value = 1d + Math.Exp(-alpha * t) * (-Math.Cos(dampedOmega * t) + sine * Math.Sin(dampedOmega * t));
        }
        else
        {
            double root = omega * Math.Sqrt(zeta * zeta - 1d);
            double r1 = -alpha + root;
            double r2 = -alpha - root;
            // A1 + A2 = -1 and A1*r1 + A2*r2 = velocity.
            double a1 = (velocity - r2 * -1d) / (r1 - r2);
            double a2 = -1d - a1;
            value = 1d + a1 * Math.Exp(r1 * t) + a2 * Math.Exp(r2 * t);
        }

        return double.IsFinite(value);
    }

    private static bool TryGetOscillatorRange(SpringState state, out double minimum, out double maximum)
    {
        minimum = default;
        maximum = default;
        double omega = Math.Sqrt(state.Stiffness / (double)state.Mass);
        double zeta = state.Damping / (2d * Math.Sqrt((double)state.Stiffness * state.Mass));
        double velocity = state.InitialVelocity;
        if (!double.IsFinite(omega) || !double.IsFinite(zeta) || !double.IsFinite(velocity))
            return false;

        double radius;
        if (Math.Abs(zeta - 1d) <= 1e-4)
        {
            // |e^{-wt} * (-1 + (v0 - w) t)| <= 1 + |v0 - w| / (w * e), the second term peaking at t = 1/w.
            radius = 1d + Math.Abs(velocity - omega) / (omega * Math.E);
        }
        else if (zeta < 1d)
        {
            double dampedOmega = omega * Math.Sqrt(1d - zeta * zeta);
            double sine = (velocity - zeta * omega) / dampedOmega;
            radius = Math.Sqrt(1d + sine * sine);
        }
        else
        {
            double root = omega * Math.Sqrt(zeta * zeta - 1d);
            double r1 = -zeta * omega + root;
            double r2 = -zeta * omega - root;
            double a1 = (velocity - r2 * -1d) / (r1 - r2);
            double a2 = -1d - a1;
            radius = Math.Abs(a1) + Math.Abs(a2);
        }

        if (!double.IsFinite(radius))
            return false;

        minimum = 1d - radius;
        maximum = 1d + radius;
        return true;
    }

    private static double Smootherstep(double t)
    {
        double clamped = Math.Clamp(t, 0d, 1d);
        return clamped * clamped * clamped * (clamped * (clamped * 6d - 15d) + 10d);
    }

    internal sealed record SpringState(float Mass, float Stiffness, float Damping, float InitialVelocity);
}
