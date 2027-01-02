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

    // Set by a scene that evaluates a whole frame: the clips of HTML compositions evaluated in it, which it then gives what to draw.
    // Not for a time sample or a layer query, whose resources are not part of the frame.
    internal HtmlGroupRegistry? HtmlGroups { get; set; }

    internal Drawable? SampledDrawable { get; set; }

    // The drawable whose filter effects are being reconciled, also for an effect that a presenter shows from elsewhere.
    internal Drawable? FilterEffectHost { get; set; }

    internal IReadOnlyList<FilterEffectInputBoundary> InputBoundaries { get; set; } = [];

    // Keep the controller target when a nested effect stops continuing its input before the cut.
    internal Drawable? ControllerTarget { get; set; }

    // The active controller or effect target, which the authored TimeRange no longer bounds.
    internal Drawable? TimeRemappedTarget { get; set; }

    // Set while an effect or a time controller reads its drawable at a time before its start that the uncut clip showed.
    internal bool ContinuesBeforeStart { get; set; }

    // Set while an effect or a time controller reads owner before the element it was split from began: that start on this clock.
    internal (Drawable Owner, MediaTime Time)? UncutStart { get; set; }

    // That start, while it is still ahead for obj and obj moved with the cut.
    internal MediaTime? UncutStartAhead(EngineObject obj)
        => UncutStart is { } uncut && Time < uncut.Time && uncut.Owner.Start == obj.Start
            && SharesTargetClock(obj, uncut.Owner)
                ? uncut.Time
                : null;

    // Whether an effect's input at time, before inputStart, is what the uncut element showed there: the element had
    // played continuedDuration at the cut. Null keeps the current answer, at or after the start and without a cut.
    internal bool? ContinuesInputAt(MediaTime time, MediaTime inputStart, MediaTime continuedDuration)
    {
        if (continuedDuration <= MediaTime.Zero || time >= inputStart) return null;
        // Each cut rounds the duration, so after a few cuts it can be a flick or two short of the controller's clock.
        MediaTime first = inputStart - continuedDuration;
        if (ContinuesBeforeStart && time == Time) first -= new MediaTime(2);
        return time >= first;
    }

    // Takes that answer for the input of owner. An input that continues, or inherits a continued one, keeps its mark; an
    // explicit false, as for a time before the uncut element's start, does not continue it.
    internal void ContinueInput(Drawable owner, bool? continuesBeforeStart)
    {
        if (continuesBeforeStart is { } continues)
        {
            ContinuesBeforeStart = continues;
            TimeRemappedTarget = continues ? owner : ControllerTarget;
        }
    }

    // Whether a controller or effect reads obj before its start, as the uncut element did. That holds for the drawable
    // it maps and for what moved with it at the cut. A child anchored in time keeps its own start, even one at the cut,
    // and what another element holds, such as what a presenter shows, did not move with it.
    internal bool ContinuesBefore(EngineObject obj, MediaTime? start = null)
    {
        return Time < (start ?? obj.Start)
            && TimeRemappedTarget is { } target
            && ((ContinuesBeforeStart && target.Start == obj.Start && SharesTargetClock(obj, target))
                // A group takes in a piece of another clip that was cut.
                || (!ReferenceEquals(FlowNode.GetClipOwner(obj), FlowNode.GetClipOwner(target)) && ICutClip.WasThere(obj, Time)));
    }

    // How much of the uncut clip is before obj, which is in a piece of it that a time controller of another clip plays on.
    internal MediaTime UncutOffset(EngineObject obj)
    {
        if (TimeRemappedTarget is not { } target || ICutClip.Find(obj) is not { } clip) return MediaTime.Zero;
        if (!ReferenceEquals(clip, FlowNode.GetClipOwner(target))) return clip.UncutOffset;
        return UncutStart is { } uncut && uncut.Owner.Start == obj.Start && SharesTargetClock(obj, uncut.Owner)
            ? obj.Start - uncut.Time : MediaTime.Zero;
    }

    internal static bool SharesTargetClock(EngineObject obj, EngineObject target)
    {
        if (!ReferenceEquals(FlowNode.GetClipOwner(obj), FlowNode.GetClipOwner(target)))
        {
            return false;
        }

        // Below the mapped drawable, only what takes its parent's time moved. An object directly in an element is
        // anchored too, but has no engine object above it.
        for (EngineObject current = obj;
             !ReferenceEquals(current, target) && current.FindHierarchicalParent<EngineObject>() is { } parent;
             current = parent)
        {
            if (current.IsTimeAnchor.Value) return false;
        }

        return true;
    }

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

    // A condition, so that it also reaches what evaluates again after the composition, as a graph or a delayed effect does.
    internal override ObjectSubstitution? Substitution
    {
        get => Conditions.Substitution;
        set
        {
            if (!ReferenceEquals(Conditions.Substitution, value))
                Conditions = Conditions with { Substitution = value };
        }
    }

    // A condition, so that nested scenes, time samples, delayed effects, and 3D render nodes automatically inherit it.
    internal override IPropertyValueOverride? PropertyOverrides
    {
        get => Conditions.PropertyOverrides;
        set
        {
            if (!ReferenceEquals(Conditions.PropertyOverrides, value))
                Conditions = Conditions with { PropertyOverrides = value };
        }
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

    /// <summary>Copies ambient evaluation settings from <paramref name="source"/> onto this context.</summary>
    internal void InheritFrom(CompositionContext source)
    {
        Time = source.Time;
        DisplayTime = source.DisplayTime;
        DisableResourceShare = source.DisableResourceShare;
        Conditions = source.Conditions;
        StandInTimeOffset = source.StandInTimeOffset;
    }

    /// <summary>
    /// Creates a clean derived <see cref="CompositionContext"/> at <paramref name="time"/> carrying this context's
    /// ambient settings (resource-sharing policy and output conditions, including property overrides).
    /// </summary>
    internal CompositionContext Derive(MediaTime time, bool? disableResourceShare = null, bool snapshotOverrides = false)
    {
        return new CompositionContext(time)
        {
            DisableResourceShare = disableResourceShare ?? DisableResourceShare,
            Conditions = snapshotOverrides ? Conditions.Snapshot() : Conditions,
        };
    }

    /// <summary>Captures an independent evaluation clock while preserving this context's services and policies.</summary>
    /// <remarks>The captured context belongs to the current render request; it must not outlive its services.</remarks>
    public virtual CompositionContext WithTime(MediaTime time)
    {
        var result = (CompositionContext)MemberwiseClone();
        result.Time = time;
        result.DisableResourceShare = true;
        result.Conditions = Conditions.Snapshot();
        result.Flow = null;
        result.FlowOwner = null;
        result.ReplayedFlow = null;
        result.HtmlGroups = null;
        return result;
    }

    public virtual T Get<T>(IProperty<T> property)
    {
        if (property == null)
            throw new ArgumentNullException(nameof(property));
        return property is IExpressionProperty<T> expressionProperty ? expressionProperty.Evaluate(this) : property.Value;
    }
}
