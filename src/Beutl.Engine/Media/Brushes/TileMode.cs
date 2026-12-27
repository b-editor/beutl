using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Media;

/// <summary>
/// Describes how a <see cref="TileBrush"/> is tiled.
/// </summary>
public enum TileMode
{
    /// <summary>
    /// A single repeat of the content will be displayed.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TileMode_None), ResourceType = typeof(GraphicsStrings))]
    None,

    /// <summary>
    /// The content will be repeated horizontally, with alternate tiles mirrored.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TileMode_FlipX), ResourceType = typeof(GraphicsStrings))]
    FlipX,

    /// <summary>
    /// The content will be repeated vertically, with alternate tiles mirrored.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TileMode_FlipY), ResourceType = typeof(GraphicsStrings))]
    FlipY,

    /// <summary>
    /// The content will be repeated horizontally and vertically, with alternate tiles mirrored.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TileMode_FlipXY), ResourceType = typeof(GraphicsStrings))]
    FlipXY,

    /// <summary>
    /// The content will be repeated.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TileMode_Tile), ResourceType = typeof(GraphicsStrings))]
    Tile
}
