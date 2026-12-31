using System.ComponentModel.DataAnnotations;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Interpolation;
using Beutl.Media.Source;

namespace Beutl.Graphics;

[Display(Name = nameof(GraphicsStrings.SourceVideo), ResourceType = typeof(GraphicsStrings))]
[SettingKind(SettingKind.Speed)]
[SuppressResourceClassGeneration]
public partial class SourceVideo : Drawable, IOriginalDurationProvider, ITimeMappedSource
{
    public SourceVideo()
    {
        ScanProperties<SourceVideo>();
        ReorderProperties(Source, Speed, FrameInterpolation, IsLoop, OffsetPosition);
        MovePropertyBefore(FrameFit, Transform);
        HideProperties(TransferInterpretation, DeinterlaceMode, DeinterlaceFieldOrder, DeinterlaceMethod, DeinterlaceFrameRateMode);
    }

    [Display(Name = nameof(GraphicsStrings.SourceVideo_OffsetPosition), ResourceType = typeof(GraphicsStrings))]
    [SettingKind(SettingKind.Content)]
    public IExpressionProperty<MediaTime> OffsetPosition { get; } = Property.CreateExpression<MediaTime>();

    [Display(Name = nameof(GraphicsStrings.Speed), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Speed { get; } = Property.CreateAnimatable(100f);

    [Display(Name = nameof(GraphicsStrings.FrameInterpolation), Description = nameof(GraphicsStrings.FrameInterpolation_Description),
        ResourceType = typeof(GraphicsStrings))]
    public IProperty<FrameInterpolation> FrameInterpolation { get; } = Property.CreateValue(Media.FrameInterpolation.None);

    [Display(Name = nameof(GraphicsStrings.Source), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<VideoSource?> Source { get; } = Property.CreateAnimatable<VideoSource?>();

    [Display(Name = nameof(GraphicsStrings.SourceVideo_TransferInterpretation), ResourceType = typeof(GraphicsStrings))]
    [SettingKind(SettingKind.Content)]
    public IProperty<VideoTransferInterpretation> TransferInterpretation { get; } = Property.CreateValue(VideoTransferInterpretation.Auto);

    [Display(Name = nameof(GraphicsStrings.SourceVideo_Deinterlace), ResourceType = typeof(GraphicsStrings))]
    [SettingKind(SettingKind.Content)]
    public IProperty<DeinterlaceMode> DeinterlaceMode { get; } = Property.CreateValue(Media.Decoding.DeinterlaceMode.Off);

    [Display(Name = nameof(GraphicsStrings.SourceVideo_DeinterlaceFieldOrder), ResourceType = typeof(GraphicsStrings))]
    [SettingKind(SettingKind.Content)]
    public IProperty<DeinterlaceFieldOrder> DeinterlaceFieldOrder { get; } = Property.CreateValue(Media.Decoding.DeinterlaceFieldOrder.Auto);

    [Display(Name = nameof(GraphicsStrings.SourceVideo_DeinterlaceMethod), ResourceType = typeof(GraphicsStrings))]
    [SettingKind(SettingKind.Content)]
    public IProperty<DeinterlaceMethod> DeinterlaceMethod { get; } = Property.CreateValue(Media.Decoding.DeinterlaceMethod.Bwdif);

    [Display(Name = nameof(GraphicsStrings.SourceVideo_DeinterlaceFrameRate), ResourceType = typeof(GraphicsStrings))]
    [SettingKind(SettingKind.Content)]
    public IProperty<DeinterlaceFrameRateMode> DeinterlaceFrameRateMode { get; } = Property.CreateValue(Media.Decoding.DeinterlaceFrameRateMode.Frame);

    [Display(Name = nameof(GraphicsStrings.SourceVideo_IsLoop), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> IsLoop { get; } = Property.CreateAnimatable<bool>();

    [Display(Name = nameof(GraphicsStrings.FrameFit), Description = nameof(GraphicsStrings.FrameFit_Description),
        ResourceType = typeof(GraphicsStrings), GroupName = nameof(GraphicsStrings.Transform))]
    public IExpressionProperty<FrameFit> FrameFit { get; } = Property.CreateExpression(Media.FrameFit.None);

    // A project without it is saved as before.
    internal override bool SavesProperty(IProperty property)
        => (!ReferenceEquals(property, FrameInterpolation) || FrameInterpolation.Value != Media.FrameInterpolation.None)
            && base.SavesProperty(property);

    // Whether the interpolation has anything to do somewhere in a scene of sceneRate, for a video of videoRate.
    internal bool CanInterpolate(Rational videoRate, Rational sceneRate)
    {
        bool HasEffect(float speed, bool isAnimated)
            => VideoInterpolation.HasEffect(VideoInterpolation.GetStep(videoRate, sceneRate, speed), isAnimated);

        return Speed.HasExpression || (Speed.GetKeyFrameAnimation() is KeyFrameAnimation<float> { KeyFrames.Count: > 0 } animation
            ? animation.KeyFrames.Any(frame => frame is KeyFrame<float> key && HasEffect(key.Value.Value, isAnimated: true))
            : HasEffect(Speed.Value, isAnimated: false));
    }

    public VideoDeinterlaceOptions GetDeinterlaceOptions()
        => new VideoDeinterlaceOptions(DeinterlaceMode.Value, DeinterlaceFieldOrder.Value,
            DeinterlaceMethod.Value, DeinterlaceFrameRateMode.Value).Normalize();

    // The clip whose Source this property is, so that clip's decode settings apply to the property's value.
    internal static SourceVideo? FindSourceOwner(IProperty? property)
        => property?.GetOwnerObject() is SourceVideo video && ReferenceEquals(property, video.Source) ? video : null;

    public override Resource ToResource(CompositionContext context)
    {
        var resource = new Resource();
        bool versionBumped = true;
        try
        {
            resource.Reconcile(this, context, ref versionBumped);
            return resource;
        }
        catch
        {
            resource.Dispose();
            throw;
        }
    }

    public bool HasOriginalDuration()
    {
        return Source.Value != null;
    }

    public bool TryGetOriginalDuration(out MediaTime timeSpan, DecoderRegistry decoders)
    {
        using var resource = ToResource(new CompositionContext(MediaTime.Zero) { Decoders = decoders });
        // The offset is in the source's time, so it comes off before the speed applies.
        if (((Resource)resource).Source is { } source
            && source.Duration - OffsetPosition.Value is var left && left > MediaTime.Zero
            && CalculateTimeToPlay((Resource)resource, left) is var ts && ts > MediaTime.Zero)
        {
            timeSpan = ts;
            return true;
        }
        else
        {
            timeSpan = MediaTime.Zero;
            return false;
        }
    }

    // Rendering evaluates OffsetPosition and IsLoop expressions, and it wraps the position by the
    // file's length, so a file that Source switches changes the mapping as well.
    bool ITimeMappedSource.HasDynamicMapping => SwitchesFiles || IsLoop.HasExpression || OffsetPosition.HasExpression;

    bool ITimeMappedSource.HasDynamicTimeline => SwitchesFiles;

    private bool SwitchesFiles => AnimationSampler.IsAnimated(Source);

    MediaTime? ITimeMappedSource.GetSourceDuration(DecoderRegistry decoders)
    {
        using var resource = Source.Value?.ToResource(
            new CompositionContext(MediaTime.Zero) { Decoders = decoders }, GetDeinterlaceOptions());
        // An offline reader reports a zero duration; treat it as unknown so a placeholder clip keeps
        // the length the user asked for and stays resizable.
        return resource is { Duration: var duration } && duration > MediaTime.Zero ? duration : null;
    }

    private MediaTime CalculateVideoTime(MediaTime timeSpan, Resource resource, MediaTime from = default)
        => SpeedAdjustedTime.Map(Speed, resource.Speed, resource._speedIntegrator, from, timeSpan);

    private MediaTime CalculateRequestedPosition(MediaTime time, Resource resource, MediaTime start, bool integrateBeforeStart = false)
    {
        if (Speed.GetKeyFrameAnimation() is KeyFrameAnimation<float> animation)
        {
            if (integrateBeforeStart && time < start && !animation.UseGlobalClock.Value && animation.KeyFrames.Count > 0)
            {
                // The split shifted the local keys along with the pictures before the cut.
                resource._speedIntegrator.EnsureCache(animation);
                return resource._speedIntegrator.IntegrateCached(MediaTime.Zero, time - start);
            }

            return animation.UseGlobalClock.Value
                ? CalculateVideoTime(time, resource, start)
                : CalculateVideoTime(time - start, resource);
        }

        return new MediaTime((long)Math.Round((time - start).Flicks * (double)(resource.Speed / 100f)));
    }

    private static MediaTime NormalizeRequestedPosition(Resource resource, MediaTime requested, MediaTime offset, bool normalizeReverse)
    {
        // Loop boundaries are measured in source time, including the offset.
        if (resource.IsLoop && resource.Source is { IsDisposed: false } source && source.Duration > MediaTime.Zero)
            return SpeedAdjustedTime.WrapIntoDuration(requested + offset, source.Duration) - offset;

        return normalizeReverse && requested < MediaTime.Zero
            ? (resource.Source?.Duration ?? MediaTime.Zero) + requested
            : requested;
    }

    public MediaTime? CalculateOriginalTime(Resource resource)
    {
        if (resource.Source == null) return null;

        return CalculateTimeToPlay(resource, resource.Source.Duration);
    }

    private MediaTime CalculateTimeToPlay(Resource resource, MediaTime duration)
    {
        var anm = Speed.GetKeyFrameAnimation();

        // スピードのアニメーションまたはキーフレームが 1 つもない場合は、単純に逆変換する
        if (anm is not KeyFrameAnimation<float> keyFrameAnimation || keyFrameAnimation.KeyFrames.Count == 0)
        {
            return new MediaTime((long)(duration.Flicks / (Speed.Value / 100.0)));
        }

        // Invert the same interval playback integrates, keeping the search bounds clip-relative.
        MediaTime start = keyFrameAnimation.UseGlobalClock.Value ? TimeRange.Value.Start : MediaTime.Zero;
        long maxLength = long.MaxValue - Math.Max(0, start.Flicks);
        MediaTime low = MediaTime.Zero;
        MediaTime high = new(Math.Min(duration.Flicks, maxLength));
        MediaTime videoTimeAtHigh = CalculateVideoTime(start + high, resource, start);
        const int maxIterations = 50;
        const double toleranceSeconds = 1.0 / 60.0; // 1フレーム以下の精度

        // 速度が非常に遅い場合に備えて high を段階的に拡大する
        const int maxHighExpansions = 20;
        int expansionCount = 0;
        while (videoTimeAtHigh < duration
               && expansionCount < maxHighExpansions
               && high.Flicks < maxLength)
        {
            high = new MediaTime(high.Flicks + Math.Min(high.Flicks, maxLength - high.Flicks));
            videoTimeAtHigh = CalculateVideoTime(start + high, resource, start);
            expansionCount++;
        }

        for (int i = 0; i < maxIterations; i++)
        {
            var mid = new MediaTime(low.Flicks + (high.Flicks - low.Flicks) / 2);
            MediaTime videoTime = CalculateVideoTime(start + mid, resource, start);

            if (Math.Abs((videoTime - duration).ToSeconds()) < toleranceSeconds)
            {
                return mid;
            }

            if (videoTime < duration)
            {
                low = mid;
            }
            else
            {
                high = mid;
            }
        }

        return new MediaTime(low.Flicks + (high.Flicks - low.Flicks) / 2);
    }

    public new partial class Resource : Drawable.Resource
    {
        internal readonly SpeedIntegrator _speedIntegrator = new();
        private MediaTime _offsetPosition;
        private float _speed;
        private VideoTransferInterpretation _transferInterpretation;
        private bool _isLoop;
        private FrameFit _frameFit;
        private FrameInterpolation _frameInterpolation;
        // What the interpolation goes by: how many frames of the video pass from one frame of the scene to the next, whether the speed
        // changes, and the folder of the project.
        private Rational _sceneRate;
        private bool _isSpeedAnimated;
        private string? _folder;
        private bool _isThumbnail;

        public MediaTime OffsetPosition { get => _offsetPosition; set => _offsetPosition = value; }

        public float Speed { get => _speed; set => _speed = value; }

        public VideoSource.Resource? Source { get; set; }

        public VideoTransferInterpretation TransferInterpretation { get => _transferInterpretation; set => _transferInterpretation = value; }

        public bool IsLoop { get => _isLoop; set => _isLoop = value; }

        public FrameFit FrameFit { get => _frameFit; set => _frameFit = value; }

        public FrameInterpolation FrameInterpolation { get => _frameInterpolation; set => _frameInterpolation = value; }

        public new SourceVideo? GetOriginal() => (SourceVideo?)base.GetOriginal();

        public new SourceVideo RequireOriginal() => (SourceVideo)base.RequireOriginal();

        public MediaTime RenderedPosition { get; internal set; }

        public MediaTime RequestedPosition { get; internal set; }

        // Where in the file the picture that is drawn is.
        internal MediaTime SourcePosition => RequestedPosition + OffsetPosition;

        // How what is drawn comes about where the video is slow enough to have something between its frames, or null for the nearest one.
        internal VideoInterpolation? GetInterpolation()
        {
            // A thumbnail shows the frame itself.
            if (FrameInterpolation == FrameInterpolation.None || _isThumbnail || Source is not { IsDisposed: false, IsOffline: false } source)
                return null;

            double step = VideoInterpolation.GetStep(source.FrameRate, _sceneRate, Speed);
            return VideoInterpolation.HasEffect(step, _isSpeedAnimated)
                ? new VideoInterpolation(
                    FrameInterpolation, source.GetMoment(SourcePosition), (int)Math.Round(step * FrameMoment.Phases), _folder)
                : null;
        }

        protected override Size MeasureCore(Size availableSize)
        {
            if (Source?.IsDisposed == false)
            {
                return FrameFit.CalculateSize(availableSize, Source.LogicalFrameSize.ToSize(1));
            }
            else
            {
                return Size.Empty;
            }
        }

        protected override void OnDraw(GraphicsContext2D context)
            => DrawInternal(context);

        internal void DrawInternal(GraphicsContext2D context, MediaTime? previewSourcePosition = null)
        {
            if (Source?.IsDisposed == false)
            {
                MediaTime sourcePosition = previewSourcePosition ?? SourcePosition;
                int frame = Source.GetFrameIndex(sourcePosition);
                using (context.PushFrameFit(FrameFit, Source.LogicalFrameSize.ToSize(1)))
                {
                    context.DrawVideoSource(
                        Source, frame, previewSourcePosition.HasValue ? null : GetInterpolation(), Brushes.Resource.White, null, TransferInterpretation);
                }

                RenderedPosition = previewSourcePosition.HasValue ? sourcePosition - OffsetPosition : RequestedPosition;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Source?.Dispose();
                Source = null;
            }

            _speedIntegrator.Dispose();
            base.Dispose(disposing);
        }

        public override void Reconcile(EngineObject obj, CompositionContext context, ref bool versionBumped)
        {
            base.Reconcile(obj, context, ref versionBumped);
            var video = (SourceVideo)obj;
            ResourceReconciler.ReconcileValue(this, context, video.OffsetPosition, ref _offsetPosition, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, video.Speed, ref _speed, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, video.TransferInterpretation, ref _transferInterpretation, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, video.IsLoop, ref _isLoop, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, video.FrameFit, ref _frameFit, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, video.FrameInterpolation, ref _frameInterpolation, ref versionBumped);
            _isThumbnail = context.IsThumbnail;
            if (_frameInterpolation != FrameInterpolation.None)
                ReconcileInterpolation(video, context, ref versionBumped);

            var source = context.Get(video.Source);
            VideoDeinterlaceOptions deinterlace = video.GetDeinterlaceOptions();
            if (source == null ? Source != null : source != Source?.GetOriginal())
            {
                var previous = Source;
                Source = source?.ToResource(context, deinterlace);
                previous?.Dispose();
                BumpVersion(ref versionBumped);
            }
            else if (source != null && Source is { } resource)
            {
                bool sourceChanged = false;
                resource.Reconcile(source, context, deinterlace, ref sourceChanged);
                if (sourceChanged)
                    BumpVersion(ref versionBumped);
            }

            MediaTime start = context.GetPreviewTimeRange(video)?.Start ?? video.TimeRange.Value.Start;
            UpdatePosition(video, context, start);
            if (GetType() == typeof(Resource))
                CompleteReconciliation(context);
        }

        private void ReconcileInterpolation(SourceVideo video, CompositionContext context, ref bool versionBumped)
        {
            string? folder = ProjectFolder.Find(video);
            bool isSpeedAnimated = video.Speed.GetKeyFrameAnimation() is { KeyFrames.Count: > 0 } || video.Speed.HasExpression;
            if (_sceneRate == context.FrameRate && _isSpeedAnimated == isSpeedAnimated && _folder == folder)
                return;

            (_sceneRate, _isSpeedAnimated, _folder) = (context.FrameRate, isSpeedAnimated, folder);
            BumpVersion(ref versionBumped);
        }

        private void UpdatePosition(SourceVideo obj, CompositionContext context, MediaTime start)
        {
            MediaTime time = context.Time;
            bool continuesBeforeStart = context.ContinuesBefore(obj, start);
            bool integrateBeforeStart = continuesBeforeStart;
            // A time before the start that the uncut element showed is read from the offset; every other negative time
            // is read back from the end of the file.
            bool normalizeReverse = !continuesBeforeStart || time >= start;
            // Before the uncut element began, a keyed speed stays where it started, which the cut moved before this start.
            if (context.UncutStartAhead(obj) is { } uncutStart
                && obj.Speed.GetKeyFrameAnimation() is KeyFrameAnimation<float> { KeyFrames.Count: > 0 } keys)
            {
                if (!keys.UseGlobalClock.Value)
                    (time, integrateBeforeStart, normalizeReverse) = (uncutStart, true, false);
                // On the scene's clock it plays nothing before the scene starts, so an uncut element there was not read back from the end.
                else if (uncutStart <= MediaTime.Zero)
                    normalizeReverse = false;
            }

            RequestedPosition = NormalizeRequestedPosition(this, obj.CalculateRequestedPosition(time, this, start, integrateBeforeStart),
                OffsetPosition, normalizeReverse);

            if (RequestedPosition != RenderedPosition)
            {
                Version++;
            }
        }
    }
}
