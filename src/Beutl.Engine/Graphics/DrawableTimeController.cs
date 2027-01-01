using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Language;

namespace Beutl.Graphics;

[Display(Name = nameof(GraphicsStrings.DrawableTimeController), ResourceType = typeof(GraphicsStrings))]
public sealed partial class DrawableTimeController : Drawable, IPresenter<Drawable>, IFlowInputOperator
{
    public DrawableTimeController()
    {
        ScanProperties<DrawableTimeController>();
        HideProperty(GridOffset);
        HideProperty(PlayedDuration);
        HideProperty(UncutDuration);
    }

    [Display(Name = nameof(GraphicsStrings.Target), ResourceType = typeof(GraphicsStrings))]
    [SuppressResourceClassGeneration]
    public IExpressionProperty<Drawable?> Target { get; } = Property.CreateReference<Drawable?>();

    FlowInputKind IFlowInputOperator.RequiredInput => FlowInputKind.Drawable;

    string IFlowInputOperator.MissingInputMessage => MessageStrings.FlowInputMissingDrawable;

    [Display(Name = nameof(GraphicsStrings.DrawableTimeController_OffsetPosition), ResourceType = typeof(GraphicsStrings))]
    [SettingKind(SettingKind.Content)]
    public IExpressionProperty<MediaTime> OffsetPosition { get; } = Property.CreateExpression<MediaTime>();

    [Display(Name = nameof(GraphicsStrings.Speed), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Speed { get; } = Property.CreateAnimatable(100f);

    [Display(Name = nameof(GraphicsStrings.DrawableTimeController_AdjustTimeRange), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> AdjustTimeRange { get; } = Property.CreateExpression<bool>();

    [Display(Name = nameof(GraphicsStrings.DrawableTimeController_FrameRate), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    [Unit(PropertyUnit.FramesPerSecond)]
    [NumberChoices(12, 15, 24, 30, 60, ZeroName = nameof(Strings.Off), ResourceType = typeof(Strings))]
    public IExpressionProperty<float> FrameRate { get; } = Property.CreateExpression<float>();

    // What the clip this one was split from played before the cut: a split writes it for a frame-counting controller,
    // and for one whose back piece starts before its target, so both keep the uncut clip's grid or place (#3894, #6296).
    [Browsable(false)]
    public IProperty<MediaTime> GridOffset { get; } = Property.CreateValue<MediaTime>();

    // How much the clip this one was split from had played at the cut, and how long its target was then. A split writes them where the
    // length decides what plays, as for Reverse and Loop, and where the target is another element's. The piece then plays on as the uncut
    // clip did, and GridOffset is how far the cut moved the target (#6320, #6352, #6562, #6601).
    [Browsable(false)]
    public IProperty<MediaTime> PlayedDuration { get; } = Property.CreateValue<MediaTime>();

    [Browsable(false)]
    public IProperty<MediaTime> UncutDuration { get; } = Property.CreateValue<MediaTime>();

    [Display(Name = nameof(GraphicsStrings.DrawableTimeController_Loop), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> Loop { get; } = Property.CreateExpression<bool>();

    [Display(Name = nameof(GraphicsStrings.DrawableTimeController_Reverse), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> Reverse { get; } = Property.CreateExpression<bool>();

    [Display(Name = nameof(GraphicsStrings.DrawableTimeController_HoldFirstFrame), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> HoldFirstFrame { get; } = Property.CreateExpression<bool>();

    [Display(Name = nameof(GraphicsStrings.DrawableTimeController_HoldLastFrame), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> HoldLastFrame { get; } = Property.CreateExpression<bool>();

    // uncutOffset is how far cuts moved the target's start, so the uncut target began by so much before it.
    private MediaTime CalculateTargetTime(MediaTime currentTime, Resource resource, Drawable? targetDrawable,
        out bool continuesBeforeStart, out bool beforeTargetStart, out MediaTime uncutOffset)
    {
        continuesBeforeStart = false;
        beforeTargetStart = false;
        uncutOffset = MediaTime.Zero;
        if (targetDrawable == null)
            return currentTime;

        MediaTime targetStart = targetDrawable.TimeRange.Value.Start;
        MediaTime targetDuration = targetDrawable.TimeRange.Value.Duration;

        if (targetDuration <= MediaTime.Zero)
            return currentTime;

        uncutOffset = resource.GridOffset;
        bool playsOn = resource.PlayedDuration != MediaTime.Zero || resource.UncutDuration > MediaTime.Zero;
        // How far the target begins after the uncut one that is played. Another clip tells it itself, as not every one played was cut.
        MediaTime cutOffset = MediaTime.Zero;
        if (ICutClip.Find(this, targetDrawable) is { } clip)
        {
            (cutOffset, targetDuration) = (clip.UncutOffset, clip.UncutLength);
        }
        else if (resource.UncutDuration > MediaTime.Zero)
        {
            targetDuration = resource.UncutDuration;
        }

        uncutOffset += cutOffset;

        MediaTime baseTime = currentTime - TimeRange.Value.Start;

        // 1. AdjustTimeRange: baseTime = currentTime - Target's Start, on the target's clock.
        if (resource.AdjustTimeRange)
        {
            baseTime = currentTime - targetStart + cutOffset;
        }

        // 2. OffsetPosition
        baseTime += resource.OffsetPosition;

        // 3. Speed: reflect speed changes via integration
        var anm = Speed.GetKeyFrameAnimation();
        if (anm is KeyFrameAnimation<float> keyFrameAnimation && keyFrameAnimation.KeyFrames.Count > 0)
        {
            MediaTime start = keyFrameAnimation.UseGlobalClock.Value ? TimeRange.Value.Start : MediaTime.Zero;
            baseTime = SpeedAdjustedTime.Map(Speed, resource.Speed, resource.SpeedIntegrator, start, start + baseTime,
                playsBeforeZero: resource.PlayedDuration > MediaTime.Zero && !keyFrameAnimation.UseGlobalClock.Value);
        }
        else
        {
            baseTime = new MediaTime((long)(baseTime.Flicks * (resource.Speed / 100.0)));
        }

        baseTime += resource.PlayedDuration;

        // 4. Reverse: time = targetDuration - time
        if (resource.Reverse)
        {
            baseTime = targetDuration - baseTime;
        }

        // 5. Loop: time = time % targetDuration
        if (resource.Loop)
        {
            baseTime = SpeedAdjustedTime.WrapIntoDuration(baseTime, targetDuration);
        }

        // 6. HoldFirstFrame/HoldLastFrame: clamp out-of-range time
        if (resource.HoldFirstFrame && baseTime < MediaTime.Zero)
        {
            baseTime = MediaTime.Zero;
        }

        if (resource.HoldLastFrame && baseTime > targetDuration)
        {
            baseTime = targetDuration;
        }

        // 7. FrameRate: quantize (0 = disabled), on the grid of the clip this one was split from
        if (resource.FrameRate > 0)
        {
            MediaTime gridOffset = playsOn ? MediaTime.Zero : resource.GridOffset;
            double frameNum = (baseTime + gridOffset).ToSeconds() * resource.FrameRate;
            baseTime = MediaTime.FromSeconds(Math.Floor(frameNum) / resource.FrameRate) - gridOffset;
        }

        if (playsOn)
            baseTime -= resource.GridOffset;
        baseTime -= cutOffset;

        beforeTargetStart = baseTime < MediaTime.Zero;
        continuesBeforeStart = ContinuesTargetBeforeStart(baseTime, uncutOffset);

        // Convert to absolute time by adding Target's Start
        return targetStart + baseTime;
    }

    // A time before the target's start continues the uncut clip when its uncut time, result + uncutOffset, had reached
    // the target's start. Truncating speed in playback can leave that a flick or two below zero at the frame it begins.
    private static bool ContinuesTargetBeforeStart(MediaTime result, MediaTime uncutOffset)
        => uncutOffset > MediaTime.Zero && result < MediaTime.Zero && result + uncutOffset >= new MediaTime(-2);

    public partial class Resource
    {
        internal readonly Media.SpeedIntegrator SpeedIntegrator = new();
        private Drawable.Resource? _target;
        private FlowNode? _flowTarget;
        private EngineObject? _flowOwner;
        private IReadOnlyList<FlowNode> _flowInputs = [];

        internal override IReadOnlyList<FlowNode> FlowInputs => _flowInputs;

        internal override EngineObject? FlowOwner => _flowOwner;

        public Drawable.Resource? Target => _target;

        protected override void RenderCore(GraphicsContext2D context)
        {
            Target?.Render(context);
        }

        protected override Size MeasureCore(Size availableSize)
        {
            return Target?.Measure(availableSize) ?? Size.Empty;
        }

        protected override void OnDraw(GraphicsContext2D context)
        {
        }

        partial void PostReconcile(DrawableTimeController obj, CompositionContext context)
        {
            _flowOwner = FlowNode.ConsumeOwner(context);
            Drawable? targetDrawable = null;
            FlowNode? flowTarget = null;
            StandInClock? targetClock = null;
            if (context.ReplayedFlow is { } replay && ReferenceEquals(replay.Object, obj))
            {
                _flowOwner = replay.FlowOwner;
                flowTarget = replay.Inputs.FirstOrDefault(input => input.Object is Drawable);
                targetDrawable = flowTarget?.Object as Drawable;
            }
            else if (context.Flow != null)
            {
                for (int i = 0; i < context.Flow.Count; i++)
                {
                    if (context.Flow[i] is Drawable.Resource d)
                    {
                        targetDrawable = d.GetOriginal();
                        flowTarget = FlowNode.Capture(d);
                        context.Flow.RemoveAt(i);
                        break;
                    }
                }
            }
            else
            {
                targetDrawable = ResourceReconciler.EvaluateValue(context, obj.Target, out targetClock);
            }
            if (!ReferenceEquals(flowTarget, _flowTarget))
            {
                _flowTarget = flowTarget;
                _flowInputs = flowTarget == null ? [] : [flowTarget];
            }

            var originalContextTime = context.Time;
            MediaTime? previousDisplayTime = context.DisplayTime;
            Drawable? previousControllerTarget = context.ControllerTarget;
            Drawable? previousRemappedTarget = context.TimeRemappedTarget;
            bool previousContinuesBeforeStart = context.ContinuesBeforeStart;
            (Drawable Owner, MediaTime Time)? previousUncutStart = context.UncutStart;
            ObjectSubstitution? previousSubstitution = context.Substitution;
            MediaTime? previousStandInTimeOffset = context.StandInTimeOffset;
            try
            {
                // UncutStart is a time on the clock that this controller remaps, so it says nothing about the target's.
                context.UncutStart = null;
                context.DisplayTime ??= originalContextTime;
                if (targetClock is { } clock)
                {
                    context.Substitution = clock.Substitution;
                    context.StandInTimeOffset =
                        (previousStandInTimeOffset ?? MediaTime.Zero) + (clock.Time - originalContextTime);
                }
                bool hasTargetClock = targetClock is not null && targetDrawable is not null;
                // The elapsed time off the controller's own start is on the controller's clock; only
                // AdjustTimeRange counts from the target's start, which is on the target's clock.
                MediaTime calculationTime = hasTargetClock && AdjustTimeRange
                    ? targetClock!.Value.Time
                    : context.Time;
                context.Time = obj.CalculateTargetTime(calculationTime, this, targetDrawable,
                    out bool continuesBeforeStart, out bool beforeTargetStart, out MediaTime uncutOffset);
                context.ControllerTarget = context.TimeRemappedTarget = targetDrawable;
                // Counted from the target's own start, what another element holds runs on that element's clock, which
                // the cut did not move, so what an outer controller or effect continues stops at this one.
                if (AdjustTimeRange && targetDrawable != null && previousRemappedTarget != null
                    && !ReferenceEquals(FlowNode.GetClipOwner(targetDrawable), FlowNode.GetClipOwner(previousRemappedTarget)))
                {
                    context.ContinuesBeforeStart = false;
                }

                // It places the uncut time before this target, so its answer replaces the outer one.
                if (uncutOffset > MediaTime.Zero && beforeTargetStart)
                    context.ContinuesBeforeStart = continuesBeforeStart;
                else
                    context.ContinuesBeforeStart |= continuesBeforeStart;
                // Before it, the uncut clip was still waiting for its start.
                if (uncutOffset > MediaTime.Zero && targetDrawable != null)
                    context.UncutStart = (targetDrawable, targetDrawable.TimeRange.Value.Start - uncutOffset);
                bool changed = false;
                if (_flowTarget != null)
                    _flowTarget.Reconcile(context, ref _target, ref changed);
                else
                    ResourceReconciler.ReconcileResource(
                        context: context,
                        value: targetDrawable,
                        field: ref _target,
                        changed: ref changed);
                if (changed)
                    Version++;
            }
            finally
            {
                context.Time = originalContextTime;
                context.DisplayTime = previousDisplayTime;
                context.ControllerTarget = previousControllerTarget;
                context.TimeRemappedTarget = previousRemappedTarget;
                context.ContinuesBeforeStart = previousContinuesBeforeStart;
                context.UncutStart = previousUncutStart;
                context.Substitution = previousSubstitution;
                context.StandInTimeOffset = previousStandInTimeOffset;
            }
        }

        partial void PostDispose(bool disposing)
        {
            _target?.Dispose();
            _flowTarget = null;
            _flowInputs = [];
            SpeedIntegrator.Dispose();
        }
    }
}
