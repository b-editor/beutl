using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics3D;

/// <summary>What an <see cref="Extrusion3D"/> takes the outline it extrudes from.</summary>
public enum ExtrusionOutlineSource
{
    /// <summary>
    /// The outlines of the shapes and text, as exact curves, before filter effects. Images, video, masks and clips add
    /// nothing.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.ExtrusionOutlineSource_Shapes), ResourceType = typeof(GraphicsStrings))]
    Shapes,

    /// <summary>
    /// The opaque part of what the drawables draw, filter effects, masks, images and video included, traced from a 2D
    /// render of them at one pixel per canvas unit.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.ExtrusionOutlineSource_Pixels), ResourceType = typeof(GraphicsStrings))]
    Pixels,
}
