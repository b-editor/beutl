using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;

namespace Beutl.Graphics;

[Display(Name = nameof(GraphicsStrings.SourceImage), ResourceType = typeof(GraphicsStrings))]
public partial class SourceImage : Drawable
{
    public SourceImage()
    {
        ScanProperties<SourceImage>();
    }

    [Display(Name = nameof(GraphicsStrings.Source), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<ImageSource?> Source { get; } = Property.CreateExpression<ImageSource?>();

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

    public new partial class Resource
    {
        private readonly MediaFrameClip _frameClip = new();

        partial void PostReconcile(SourceImage obj, CompositionContext context)
        {
            Size natural = Source?.FrameSize.ToSize(1) ?? default;
            MediaFrameFit.Layout layout = MediaFrameFit.Compute(
                natural, FitMode, FrameWidth, FrameHeight, FocalPoint, CornerRadius);
            if (_frameClip.Sync(layout.FrameSize, CornerRadius, context))
            {
                Version++;
            }
        }

        partial void PreDispose(bool disposing)
        {
            if (disposing)
            {
                _frameClip.Dispose();
            }
        }

        protected override Size MeasureCore(Size availableSize)
        {
            if (Source != null)
            {
                return MediaFrameFit.ResolveBounds(
                    Source.FrameSize.ToSize(1), FitMode, FrameWidth, FrameHeight);
            }
            else
            {
                return default;
            }
        }

        protected override void OnDraw(GraphicsContext2D context)
        {
            if (Source != null)
            {
                Size natural = Source.FrameSize.ToSize(1);
                MediaFrameFit.Layout layout = MediaFrameFit.Compute(
                    natural, FitMode, FrameWidth, FrameHeight, FocalPoint, CornerRadius);
                if (!layout.HasClip && layout.Transform.IsIdentity)
                {
                    context.DrawImageSource(Source, Brushes.Resource.White, null);
                    return;
                }

                using (layout.HasClip
                    ? MediaFrameFit.PushFrameClip(context, layout, CornerRadius, _frameClip.Resource)
                    : default(PushedState))
                using (layout.Transform.IsIdentity ? default(PushedState) : context.PushTransform(layout.Transform))
                {
                    context.DrawImageSource(Source, Brushes.Resource.White, null);
                }
            }
        }
    }
}
