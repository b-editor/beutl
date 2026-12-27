using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

/// <summary>The side of each opaque part from which <see cref="PixelSortEffect"/> draws out its colors.</summary>
public enum PixelSortExtensionSide
{
    /// <summary>To the right, or down when the sort is vertical.</summary>
    [Display(Name = nameof(GraphicsStrings.PixelSortExtensionSide_End), ResourceType = typeof(GraphicsStrings))]
    End = 0,

    /// <summary>To the left, or up when the sort is vertical.</summary>
    [Display(Name = nameof(GraphicsStrings.PixelSortExtensionSide_Start), ResourceType = typeof(GraphicsStrings))]
    Start = 1,

    [Display(Name = nameof(GraphicsStrings.PixelSortExtensionSide_Both), ResourceType = typeof(GraphicsStrings))]
    Both = 2,
}
