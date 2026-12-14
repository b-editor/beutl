using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Media;

/// <summary>
/// How <see cref="Beutl.Graphics.Shapes.TextBlock"/> breaks long lines when
/// <see cref="Beutl.Graphics.Shapes.TextBlock.MaxWidth"/> is positive.
/// </summary>
public enum TextWrapping
{
    /// <summary>
    /// Never wrap. Explicit line breaks are kept and lines may exceed MaxWidth.
    /// This is the default, so existing scenes render exactly as before.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TextWrapping_NoWrap), ResourceType = typeof(GraphicsStrings))]
    NoWrap,

    /// <summary>
    /// Break lines at word boundaries (spaces) so each line fits within MaxWidth.
    /// A single word longer than MaxWidth is broken between characters as a fallback,
    /// which also handles CJK text that has no spaces between words.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TextWrapping_Wrap), ResourceType = typeof(GraphicsStrings))]
    Wrap,

    /// <summary>
    /// Break lines at word boundaries, but a word longer than MaxWidth is kept whole
    /// and overflows the line instead of being broken between characters.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TextWrapping_WrapWithOverflow), ResourceType = typeof(GraphicsStrings))]
    WrapWithOverflow,

    /// <summary>
    /// Break lines between any characters (grapheme clusters) so each line is filled
    /// up to MaxWidth, regardless of word boundaries.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TextWrapping_CharacterWrap), ResourceType = typeof(GraphicsStrings))]
    CharacterWrap,
}
