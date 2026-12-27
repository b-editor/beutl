using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

/// <summary>The side of a picture to which <see cref="PixelSortEffect"/> lets its pixels flow out.</summary>
public enum PixelSortFlowSide
{
    /// <summary>To the right, or down when the sort is vertical.</summary>
    [Display(Name = nameof(GraphicsStrings.PixelSortFlowSide_End), ResourceType = typeof(GraphicsStrings))]
    End = 0,

    /// <summary>To the left, or up when the sort is vertical.</summary>
    [Display(Name = nameof(GraphicsStrings.PixelSortFlowSide_Start), ResourceType = typeof(GraphicsStrings))]
    Start = 1,

    [Display(Name = nameof(GraphicsStrings.PixelSortFlowSide_Both), ResourceType = typeof(GraphicsStrings))]
    Both = 2,
}
