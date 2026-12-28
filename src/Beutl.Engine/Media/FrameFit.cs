using System.ComponentModel.DataAnnotations;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Language;

namespace Beutl.Media;

/// <summary>
/// Describes how a picture is sized by the frame that it is placed on. Its own scale applies on top.
/// </summary>
public enum FrameFit
{
    /// <summary>
    /// The picture has the size of its own pixels, whatever the frame is.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Stretch_None), Description = nameof(GraphicsStrings.FrameFit_None_Description), ResourceType = typeof(GraphicsStrings))]
    None,

    /// <summary>
    /// The whole picture is inside the frame, as large as it can be with its aspect ratio.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Stretch_Uniform), Description = nameof(GraphicsStrings.FrameFit_Fit_Description), ResourceType = typeof(GraphicsStrings))]
    Fit,

    /// <summary>
    /// The picture covers the whole frame, as small as it can be with its aspect ratio. What is outside the frame is cut off.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Stretch_UniformToFill), Description = nameof(GraphicsStrings.FrameFit_Fill_Description), ResourceType = typeof(GraphicsStrings))]
    Fill,
}

/// <summary>
/// Provides extension methods for <see cref="FrameFit"/>.
/// </summary>
public static class FrameFitExtensions
{
    /// <summary>
    /// Calculates the scale that sizes a picture by a frame.
    /// </summary>
    /// <param name="fit">How the picture is sized.</param>
    /// <param name="frameSize">The size of the frame. An infinite side does not limit the picture.</param>
    /// <param name="contentSize">The size of the picture.</param>
    /// <returns>The scale of both sides, which is 1 for a picture or a frame without a size.</returns>
    public static float CalculateScale(this FrameFit fit, Size frameSize, Size contentSize)
    {
        Stretch stretch = fit switch
        {
            FrameFit.Fit => Stretch.Uniform,
            FrameFit.Fill => Stretch.UniformToFill,
            _ => Stretch.None,
        };
        float scale = stretch.CalculateScaling(frameSize, contentSize).X;
        return float.IsFinite(scale) && scale > 0 ? scale : 1;
    }

    // For the drawables that have such a property: they measure as large as they draw.
    internal static Size CalculateSize(this FrameFit fit, Size frameSize, Size contentSize)
        => contentSize * fit.CalculateScale(frameSize, contentSize);

    internal static PushedState PushFrameFit(this GraphicsContext2D context, FrameFit fit, Size contentSize)
    {
        float scale = fit.CalculateScale(context.Size, contentSize);
        return scale == 1 ? new() : context.PushTransform(Matrix.CreateScale(scale, scale));
    }
}
