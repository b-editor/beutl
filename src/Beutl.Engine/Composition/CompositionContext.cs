using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;

namespace Beutl.Composition;

/// <summary>
/// Per-evaluation context flowing through the composition graph. Carries the proxy/original
/// decode selection, the resource-sharing toggle, and the resolve-time proxy density cap.
/// </summary>
/// <remarks>
/// Output conditions live in the immutable <see cref="Conditions"/>; the individual properties replace it.
/// They and <see cref="DisableResourceShare"/> are <c>set</c>, not <c>init</c>, because node-graph render nodes reuse a cached context.
/// </remarks>
public class CompositionContext(MediaTime time) : EvaluationContext(time)
{
    // A fresh instance per access, not a shared singleton: Time / DisableResourceShare / PreferProxy /
    // PreferredProxyPreset are all mutable, so a caller that writes to a context it received must not be
    // able to corrupt a global baseline for every other render.
    public static CompositionContext Default => new(MediaTime.Zero);

    public IList<EngineObject.Resource>? Flow { get; set; }

    // The object the host is evaluating from this flow. Referenced properties share the context but
    // must not inherit the host's authored input prefix merely because they belong to an element.
    internal EngineObject? FlowOwner { get; set; }

    // Set while reconciling resources, including drawables held by brushes and effects.
    internal bool ContainsScene3D { get; set; }

    internal FlowNode? ReplayedFlow { get; set; }

    internal Drawable? SampledDrawable { get; set; }

    internal IReadOnlyList<FilterEffectInputBoundary> InputBoundaries { get; set; } = [];

    // Set while a time controller evaluates its target at a remapped clock, which the target's authored
    // TimeRange no longer bounds.
    internal Drawable? TimeRemappedTarget { get; set; }

    // Set while an effect or a time controller reads its drawable at a time before its start that the uncut clip showed.
    internal bool ContinuesBeforeStart { get; set; }

    // The scene clock time being displayed before any time controller remaps Time.
    internal MediaTime? DisplayTime { get; set; }

    internal MediaTime DisplayedTime => DisplayTime ?? Time;

    /// <summary>Creates an isolated resource-evaluation session retaining the current host and snapshot.</summary>
    public virtual CompositionEvaluationSession CreateEvaluationSession() => new(WithTime(Time));

    public bool DisableResourceShare { get; set; }

    internal bool IsThumbnail { get; init; }

    internal int VideoThumbnailHeight { get; init; }

    /// <summary>The output conditions this evaluation inherits; assign it to pass every condition on at once.</summary>
    public CompositionConditions Conditions { get; set; } = CompositionConditions.Default;

    public FontManager? Fonts
    {
        get => Conditions.Fonts;
        set => Conditions = Conditions with { Fonts = value };
    }

    public DecoderRegistry? Decoders
    {
        get => Conditions.Decoders;
        set => Conditions = Conditions with { Decoders = value };
    }

    /// <inheritdoc cref="CompositionConditions.FrameRate"/>
    public Rational FrameRate
    {
        get => Conditions.FrameRate;
        set => Conditions = Conditions with { FrameRate = value };
    }

    /// <inheritdoc cref="CompositionConditions.CancellationToken"/>
    public CancellationToken CancellationToken
    {
        get => Conditions.CancellationToken;
        set => Conditions = Conditions with { CancellationToken = value };
    }

    /// <inheritdoc cref="CompositionConditions.PreferProxy"/>
    public bool PreferProxy
    {
        get => Conditions.PreferProxy;
        set => Conditions = Conditions with { PreferProxy = value };
    }

    /// <inheritdoc cref="CompositionConditions.PreferredProxyPreset"/>
    public ProxyPreset PreferredProxyPreset
    {
        get => Conditions.PreferredProxyPreset;
        set => Conditions = Conditions with { PreferredProxyPreset = value };
    }

    /// <inheritdoc cref="CompositionConditions.TargetDomain"/>
    public Rect? TargetDomain
    {
        get => Conditions.TargetDomain;
        set => Conditions = Conditions with { TargetDomain = value };
    }

    /// <inheritdoc cref="CompositionConditions.EvaluationServices"/>
    public ICompositionEvaluationServices? EvaluationServices
    {
        get => Conditions.EvaluationServices;
        set => Conditions = Conditions with { EvaluationServices = value };
    }

    /// <summary>Captures an independent evaluation clock while preserving this context's services and policies.</summary>
    /// <remarks>The captured context belongs to the current render request; it must not outlive its services.</remarks>
    public virtual CompositionContext WithTime(MediaTime time)
    {
        var result = (CompositionContext)MemberwiseClone();
        result.Time = time;
        result.DisableResourceShare = true;
        result.Flow = null;
        result.FlowOwner = null;
        result.ReplayedFlow = null;
        return result;
    }

    public virtual T Get<T>(IProperty<T> property)
    {
        if (property == null)
            throw new ArgumentNullException(nameof(property));
        if (property is IExpressionProperty<T> expressionProperty)
        {
            // An expression property applies a bound scene parameter in its own Evaluate.
            return expressionProperty.Evaluate(this);
        }

        // A value-only property has no Evaluate, so a parameter bound to it applies here.
        return PropertyOverrideConverter.TryGetOverride(this, property, out T overrideValue)
            ? overrideValue
            : property.Value;
    }

    /// <summary>Carries a copy of this context evaluating the given scene parameters.</summary>
    /// <remarks>
    /// The copy shares this context's conditions; a nested scene evaluation inherits the
    /// parameters from it while the caller's own evaluation keeps its values.
    /// </remarks>
    public CompositionContext WithParameterValues(
        IReadOnlyDictionary<string, object?> parameterValues,
        IReadOnlyDictionary<(Guid ObjectId, string PropertyName), object?> propertyOverrides)
    {
        ArgumentNullException.ThrowIfNull(parameterValues);
        ArgumentNullException.ThrowIfNull(propertyOverrides);
        var result = (CompositionContext)MemberwiseClone();
        result.ParameterValues = parameterValues;
        result.PropertyOverrides = propertyOverrides;
        return result;
    }
}
