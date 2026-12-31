using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

/// <summary>Holds the drawable's input between samples spaced from the drawable's start.</summary>
[Display(Name = nameof(GraphicsStrings.SteppedMotion), Description = nameof(GraphicsStrings.SteppedMotion_Description),
    ResourceType = typeof(GraphicsStrings))]
public sealed partial class SteppedMotion : FilterEffect, ISplittable
{
    private const double MinimumRate = 0.01;
    private const float MaximumRate = 240f;
    private static readonly MediaTime s_slack = new(2);

    public SteppedMotion()
    {
        ScanProperties<SteppedMotion>();
        HideProperty(GridOffset);
    }

    internal override bool EvaluatesInput => true;

    [Display(Name = nameof(GraphicsStrings.SteppedMotion_FrameRate),
        Description = nameof(GraphicsStrings.SteppedMotion_FrameRate_Description), ResourceType = typeof(GraphicsStrings))]
    [Range(MinimumRate, MaximumRate)]
    public IExpressionProperty<float> FrameRate { get; } = Property.CreateAnimatable(12f);

    // How long before the drawable's start its step grid began: a split sets it in the back piece to continue the grid.
    [Browsable(false)]
    public IProperty<MediaTime> GridOffset { get; } = Property.CreateValue<MediaTime>();

    void ISplittable.NotifySplitted(bool backward, MediaTime startDelta, MediaTime durationDelta)
    {
        if (backward) GridOffset.Value += startDelta;
    }

    public new partial class Resource
    {
        private KeyframedRate? _keyframedRate;

        internal FilterEffectInputSample? Sample { get; private set; }

        public override bool UsesInputEvaluation => true;

        protected override void ApplyTo(FilterEffectContext context) { }

        public override bool PrepareInput(FilterEffectInputContext input)
        {
            if (!float.IsFinite(FrameRate) || FrameRate <= 0) return false;

            MediaTime start = input.InputStart - GridOffset;
            MediaTime time = input.EvaluationContext.Time;
            MediaTime heldTime;
            if (GetOriginal() is SteppedMotion { FrameRate: var property }
                && (_keyframedRate ??= new KeyframedRate()).Follows(property))
            {
                heldTime = _keyframedRate.HeldTime(start, time);
            }
            else
            {
                // A fixed rate, or an expression's: only evaluating an expression tells its rate, so the current one
                // applies to the whole time since the start.
                Rational rate = ToRate(Math.Clamp(FrameRate, (float)MinimumRate, MaximumRate));
                // Time controllers and other effects cut fractions off, so a step can be reached a flick or two short. How many differs
                // between a clip and the pieces of a split.
                heldTime = start + (time - start + s_slack).RoundToFrame(rate, MidpointRounding.ToNegativeInfinity);
            }

            // Only a held time on the stretch the clip this one was split from covered shows as that clip showed it.
            bool continued = GridOffset > MediaTime.Zero && heldTime >= start && heldTime < input.InputStart;
            Sample = input.Evaluate(heldTime, continuesBeforeStart: continued);
            return true;
        }

        public override void RenderInput(GraphicsContext2D context, FilterEffectInputContext input)
            => Sample?.Draw(context);

        partial void PostReconcile(SteppedMotion obj, CompositionContext context) => Sample = null;

        partial void PostDispose(bool disposing)
        {
            Sample = null;
            _keyframedRate = null;
        }

        private static Rational ToRate(float value)
        {
            // The shortest round-trip decimal preserves rates such as 0.01 and 29.97 as entered.
            // Between 0.01 and 240, nine significant digits fit in 16 characters and ten fractional digits suffice.
            const long scale = 10_000_000_000;
            Span<char> text = stackalloc char[16];
            value.TryFormat(text, out int length, provider: CultureInfo.InvariantCulture);
            decimal fps = decimal.Parse(text[..length], NumberStyles.Float, CultureInfo.InvariantCulture);
            return new Rational((long)(fps * scale), scale);
        }
    }
}
