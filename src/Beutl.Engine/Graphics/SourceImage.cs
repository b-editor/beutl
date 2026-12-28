using System.ComponentModel.DataAnnotations;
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
        MovePropertyBefore(FrameFit, Transform);
    }

    [Display(Name = nameof(GraphicsStrings.Source), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<ImageSource?> Source { get; } = Property.CreateExpression<ImageSource?>();

    [Display(Name = nameof(GraphicsStrings.FrameFit), Description = nameof(GraphicsStrings.FrameFit_Description),
        ResourceType = typeof(GraphicsStrings), GroupName = nameof(GraphicsStrings.Transform))]
    public IExpressionProperty<FrameFit> FrameFit { get; } = Property.CreateExpression(Media.FrameFit.None);

    public new partial class Resource
    {
        protected override Size MeasureCore(Size availableSize)
        {
            if (Source != null)
            {
                return FrameFit.CalculateSize(availableSize, Source.FrameSize.ToSize(1));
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
                using (context.PushFrameFit(FrameFit, Source.FrameSize.ToSize(1)))
                {
                    context.DrawImageSource(Source, Brushes.Resource.White, null);
                }
            }
        }
    }
}
