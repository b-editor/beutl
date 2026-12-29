using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics;

/// <summary>
/// Defines the reference point units of an <see cref="RelativePoint"/> or 
/// <see cref="RelativeRect"/>.
/// </summary>
public enum RelativeUnit
{
    /// <summary>
    /// The point is expressed as a fraction of the containing element's size.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.RelativeUnit_Relative), ResourceType = typeof(GraphicsStrings))]
    Relative,

    /// <summary>
    /// The point is absolute (i.e. in pixels).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.RelativeUnit_Absolute), ResourceType = typeof(GraphicsStrings))]
    Absolute,
}
