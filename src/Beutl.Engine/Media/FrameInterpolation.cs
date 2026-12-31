using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Media;

/// <summary>
/// Describes what a video shows at a time between two of its frames, as when it is slowed down.
/// </summary>
public enum FrameInterpolation
{
    /// <summary>
    /// The nearest frame, as it is.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.FrameInterpolation_None), Description = nameof(GraphicsStrings.FrameInterpolation_None_Description), ResourceType = typeof(GraphicsStrings))]
    None,

    /// <summary>
    /// The two frames laid over each other.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.FrameInterpolation_Blend), Description = nameof(GraphicsStrings.FrameInterpolation_Blend_Description), ResourceType = typeof(GraphicsStrings))]
    Blend,

    /// <summary>
    /// A frame that is made from the motion between the two.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.FrameInterpolation_OpticalFlow), Description = nameof(GraphicsStrings.FrameInterpolation_OpticalFlow_Description), ResourceType = typeof(GraphicsStrings))]
    OpticalFlow,
}
