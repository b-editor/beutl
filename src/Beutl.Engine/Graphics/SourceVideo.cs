using System.ComponentModel.DataAnnotations;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;

namespace Beutl.Graphics;

[Display(Name = nameof(GraphicsStrings.SourceVideo), ResourceType = typeof(GraphicsStrings))]
[SuppressResourceClassGeneration]
public partial class SourceVideo : Drawable, IOriginalDurationProvider, ITimeMappedSource
{
    public SourceVideo()
    {
        ScanProperties<SourceVideo>();
        HideProperties(TransferInterpretation, DeinterlaceMode, DeinterlaceFieldOrder, DeinterlaceMethod, DeinterlaceFrameRateMode);
    }

    [Display(Name = nameof(GraphicsStrings.SourceVideo_OffsetPosition), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<MediaTime> OffsetPosition { get; } = Property.CreateExpression<MediaTime>();

    [Display(Name = nameof(GraphicsStrings.Speed), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> Speed { get; } = Property.CreateAnimatable(100f);

    [Display(Name = nameof(GraphicsStrings.Source), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<VideoSource?> Source { get; } = Property.CreateAnimatable<VideoSource?>();

    [Display(Name = nameof(GraphicsStrings.SourceVideo_TransferInterpretation), ResourceType = typeof(GraphicsStrings))]
    public IProperty<VideoTransferInterpretation> TransferInterpretation { get; } = Property.CreateValue(VideoTransferInterpretation.Auto);

    [Display(Name = nameof(GraphicsStrings.SourceVideo_Deinterlace), ResourceType = typeof(GraphicsStrings))]
    public IProperty<DeinterlaceMode> DeinterlaceMode { get; } = Property.CreateValue(Media.Decoding.DeinterlaceMode.Off);

    [Display(Name = nameof(GraphicsStrings.SourceVideo_DeinterlaceFieldOrder), ResourceType = typeof(GraphicsStrings))]
    public IProperty<DeinterlaceFieldOrder> DeinterlaceFieldOrder { get; } = Property.CreateValue(Media.Decoding.DeinterlaceFieldOrder.Auto);

    [Display(Name = nameof(GraphicsStrings.SourceVideo_DeinterlaceMethod), ResourceType = typeof(GraphicsStrings))]
    public IProperty<DeinterlaceMethod> DeinterlaceMethod { get; } = Property.CreateValue(Media.Decoding.DeinterlaceMethod.Bwdif);

    [Display(Name = nameof(GraphicsStrings.SourceVideo_DeinterlaceFrameRate), ResourceType = typeof(GraphicsStrings))]
    public IProperty<DeinterlaceFrameRateMode> DeinterlaceFrameRateMode { get; } = Property.CreateValue(Media.Decoding.DeinterlaceFrameRateMode.Frame);

    [Display(Name = nameof(GraphicsStrings.SourceVideo_IsLoop), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> IsLoop { get; } = Property.CreateAnimatable<bool>();

    [Display(Name = nameof(GraphicsStrings.MediaFrameFit_FitMode), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<MediaFitMode> FitMode { get; } = Property.CreateAnimatable(MediaFitMode.None);

    [Display(Name = nameof(GraphicsStrings.MediaFrameFit_FrameWidth), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    [CombinedEditor(nameof(FrameHeight), Name = nameof(Strings.Size), ResourceType = typeof(Strings))]
    public IExpressionProperty<float> FrameWidth { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.MediaFrameFit_FrameHeight), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> FrameHeight { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.MediaFrameFit_FocalPoint), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<RelativePoint> FocalPoint { get; } = Property.CreateAnimatable(RelativePoint.Center);

    [Display(Name = nameof(GraphicsStrings.MediaFrameFit_CornerRadius), ResourceType = typeof(GraphicsStrings))]
    [Range(typeof(CornerRadius), "0", "max")]
    public IExpressionProperty<CornerRadius> CornerRadius { get; } = Property.CreateAnimatable<CornerRadius>();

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
        var ts = CalculateOriginalTime((Resource)resource);
        if (ts.HasValue && ts.Value - OffsetPosition.Value > MediaTime.Zero)
        {
            timeSpan = ts.Value - OffsetPosition.Value;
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

    private MediaTime CalculateRequestedPosition(MediaTime time, Resource resource, MediaTime start)
    {
        if (Speed.GetKeyFrameAnimation() is KeyFrameAnimation<float> animation)
        {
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

        var duration = resource.Source.Duration;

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
        private readonly MediaFrameClip _frameClip = new();
        private MediaTime _offsetPosition;
        private float _speed;
        private VideoTransferInterpretation _transferInterpretation;
        private bool _isLoop;
        private MediaFitMode _fitMode;
        private float _frameWidth;
        private float _frameHeight;
        private RelativePoint _focalPoint = RelativePoint.Center;
        private CornerRadius _cornerRadius;

        public MediaTime OffsetPosition { get => _offsetPosition; set => _offsetPosition = value; }

        public float Speed { get => _speed; set => _speed = value; }

        public VideoSource.Resource? Source { get; set; }

        public VideoTransferInterpretation TransferInterpretation { get => _transferInterpretation; set => _transferInterpretation = value; }

        public bool IsLoop { get => _isLoop; set => _isLoop = value; }

        public MediaFitMode FitMode { get => _fitMode; set => _fitMode = value; }

        public float FrameWidth { get => _frameWidth; set => _frameWidth = value; }

        public float FrameHeight { get => _frameHeight; set => _frameHeight = value; }

        public RelativePoint FocalPoint { get => _focalPoint; set => _focalPoint = value; }

        public CornerRadius CornerRadius { get => _cornerRadius; set => _cornerRadius = value; }

        public new SourceVideo? GetOriginal() => (SourceVideo?)base.GetOriginal();

        public new SourceVideo RequireOriginal() => (SourceVideo)base.RequireOriginal();

        public MediaTime RenderedPosition { get; internal set; }

        public MediaTime RequestedPosition { get; internal set; }

        protected override Size MeasureCore(Size availableSize)
        {
            if (Source?.IsDisposed == false)
            {
                return MediaFrameFit.ResolveBounds(
                    Source.LogicalFrameSize.ToSize(1), _fitMode, _frameWidth, _frameHeight);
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
                MediaTime sourcePosition = previewSourcePosition ?? RequestedPosition + OffsetPosition;
                int frame = Source.GetFrameIndex(sourcePosition);

                Size natural = Source.LogicalFrameSize.ToSize(1);
                MediaFrameFit.Layout layout = MediaFrameFit.Compute(
                    natural, _fitMode, _frameWidth, _frameHeight, _focalPoint, _cornerRadius);
                if (!layout.HasClip && layout.Transform.IsIdentity)
                {
                    context.DrawVideoSource(Source, frame, Brushes.Resource.White, null, TransferInterpretation);
                }
                else
                {
                    using (layout.HasClip
                        ? MediaFrameFit.PushFrameClip(context, layout, _cornerRadius, _frameClip.Resource)
                        : default(PushedState))
                    using (layout.Transform.IsIdentity ? default(PushedState) : context.PushTransform(layout.Transform))
                    {
                        context.DrawVideoSource(Source, frame, Brushes.Resource.White, null, TransferInterpretation);
                    }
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
                _frameClip.Dispose();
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
            ResourceReconciler.ReconcileValue(this, context, video.FitMode, ref _fitMode, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, video.FrameWidth, ref _frameWidth, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, video.FrameHeight, ref _frameHeight, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, video.FocalPoint, ref _focalPoint, ref versionBumped);
            ResourceReconciler.ReconcileValue(this, context, video.CornerRadius, ref _cornerRadius, ref versionBumped);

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

            Size natural = Source?.IsDisposed == false ? Source.LogicalFrameSize.ToSize(1) : default;
            MediaFrameFit.Layout layout = MediaFrameFit.Compute(
                natural, _fitMode, _frameWidth, _frameHeight, _focalPoint, _cornerRadius);
            if (_frameClip.Sync(layout.FrameSize, _cornerRadius, context))
                BumpVersion(ref versionBumped);

            MediaTime start = context.GetPreviewTimeRange(video)?.Start ?? video.TimeRange.Value.Start;
            UpdatePosition(video, context.Time, start, context.ContinuesBeforeStart);
            if (GetType() == typeof(Resource))
                CompleteReconciliation(context);
        }

        private void UpdatePosition(SourceVideo obj, MediaTime time, MediaTime start, bool continuesBeforeStart)
        {
            // A time before the start that the clip this one was split from showed reads back from the offset, not the end.
            RequestedPosition = NormalizeRequestedPosition(this, obj.CalculateRequestedPosition(time, this, start),
                OffsetPosition, normalizeReverse: !continuesBeforeStart || time >= start);

            if (RequestedPosition != RenderedPosition)
            {
                Version++;
            }
        }
    }
}
