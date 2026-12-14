using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics;

/// <summary>
/// Describes how the media of a <see cref="SourceImage"/> or <see cref="SourceVideo"/> is fitted into its
/// frame, the equivalent of the CSS <c>object-fit</c> property.
/// </summary>
public enum MediaFitMode
{
    /// <summary>
    /// The media keeps its natural size and any frame size is ignored. This is the default, so scenes saved
    /// before frame fitting existed render exactly as they always have.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.MediaFitMode_None), ResourceType = typeof(GraphicsStrings))]
    None,

    /// <summary>
    /// The media is resized to fit entirely inside the frame while preserving its aspect ratio. Empty areas
    /// of the frame stay transparent; <see cref="SourceImage.FocalPoint"/> positions the media within them.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.MediaFitMode_Contain), ResourceType = typeof(GraphicsStrings))]
    Contain,

    /// <summary>
    /// The media is resized to completely fill the frame while preserving its aspect ratio, cropping the
    /// overflow. <see cref="SourceImage.FocalPoint"/> chooses which part of the media stays visible.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.MediaFitMode_Cover), ResourceType = typeof(GraphicsStrings))]
    Cover,

    /// <summary>
    /// The media is resized to exactly the frame size, distorting its aspect ratio when the frame's aspect
    /// ratio differs.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.MediaFitMode_Fill), ResourceType = typeof(GraphicsStrings))]
    Fill,

    /// <summary>
    /// Like <see cref="Contain"/>, but the media is never enlarged beyond its natural size.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.MediaFitMode_ScaleDown), ResourceType = typeof(GraphicsStrings))]
    ScaleDown,
}
