using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Media;

/// <summary>
/// Whether <see cref="Beutl.Graphics.Shapes.TextBlock"/> scales its text down so the
/// laid-out text fits the bounds given by
/// <see cref="Beutl.Graphics.Shapes.TextBlock.MaxWidth"/>,
/// <see cref="Beutl.Graphics.Shapes.TextBlock.MaxHeight"/> and
/// <see cref="Beutl.Graphics.Shapes.TextBlock.MaxLines"/>.
/// </summary>
public enum TextAutoFit
{
    /// <summary>Never scale the text. This is the default.</summary>
    [Display(Name = nameof(GraphicsStrings.TextAutoFit_None), ResourceType = typeof(GraphicsStrings))]
    None,

    /// <summary>
    /// Scale the effective font size down (never up, and never below the size at which
    /// the largest run is 1 px) until the wrapped text fits every positive bound.
    /// Rich-text run sizes keep their proportions under the scale.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TextAutoFit_ShrinkToFit), ResourceType = typeof(GraphicsStrings))]
    ShrinkToFit,
}
