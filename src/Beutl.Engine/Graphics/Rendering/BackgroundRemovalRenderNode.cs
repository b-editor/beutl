using Beutl.Graphics.Effects;
using Beutl.Media;
using Beutl.Media.Mattes;
using Beutl.Media.Source;

namespace Beutl.Graphics.Rendering;

// Tells the effect which frame of which file it is on, as long as nothing but the fit to the frame lies between the two.
internal sealed class BackgroundRemovalRenderNode(BackgroundRemoval.Resource effect) : FilterEffectRenderNode(effect)
{
    // The frame, and where it is drawn in the coordinates of the effect.
    internal readonly record struct Picture(MediaFrame Frame, Rect Area);

    public override void Process(RenderNodeContext context)
    {
        if (FilterEffect?.Resource is not BackgroundRemoval.Resource { IsEnabled: true } resource)
        {
            base.Process(context);
            return;
        }

        resource.SetPicture(FindPicture(this), context.Intent);
        try
        {
            base.Process(context);
        }
        finally
        {
            resource.SetPicture(null, RenderIntent.Preview);
        }
    }

    internal static Picture? FindPicture(ContainerRenderNode node)
    {
        Matrix placement = Matrix.Identity;
        RenderNode current = node;
        while (true)
        {
            switch (current)
            {
                case VideoSourceRenderNode { Pen: null, Source: { Resource: { IsOffline: false } video } } source
                    when video.GetOriginal() is VideoSource { HasUri: true, Uri: { IsFile: true } uri }:
                    return new Picture(
                        new MediaFrame(uri.LocalPath, source.Frame, video.LoadedDeinterlace),
                        new Rect(video.LogicalFrameSize.ToSize(1)).TransformToAABB(placement));

                // An SVG is drawn again at every size, so it has no pixels that a matte could belong to.
                case ImageSourceRenderNode { Pen: null, Source: { Resource: { IsOffline: false, Picture: null } image } }
                    when image.GetOriginal() is ImageSource { HasUri: true, Uri: { IsFile: true } uri }:
                    return new Picture(
                        new MediaFrame(uri.LocalPath, null), new Rect(image.FrameSize.ToSize(1)).TransformToAABB(placement));

                case TransformRenderNode { TransformOperator: TransformOperator.Prepend, Children: [var child] } transform
                    when transform.Transform is { M12: 0, M21: 0, M11: > 0, M22: > 0 }:
                    placement = transform.Transform * placement;
                    current = child;
                    break;

                case ContainerRenderNode { Children: [var only] } container when ReferenceEquals(container, node):
                    current = only;
                    break;

                // An effect that is switched off in front of this one passes the picture through as it is.
                case FilterEffectRenderNode { Children: [var passed], FilterEffect.Resource.IsEnabled: false }:
                    current = passed;
                    break;

                default:
                    return null;
            }
        }
    }
}
