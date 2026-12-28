using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Media;

/// <summary>
/// How a text is kept within a box. Lines end between words, or between characters where the writing system has no spaces, and
/// never before a character that must not start a line, such as a closing bracket or a small kana.
/// </summary>
public enum TextWrapping
{
    /// <summary>Lines end only where the text has a line break.</summary>
    [Display(Name = nameof(GraphicsStrings.TextWrapping_None), Description = nameof(GraphicsStrings.TextWrapping_None_Description),
        ResourceType = typeof(GraphicsStrings))]
    None,

    /// <summary>Lines also end at the length of the box. A word that is longer than a line is split.</summary>
    [Display(Name = nameof(GraphicsStrings.TextWrapping_Wrap), Description = nameof(GraphicsStrings.TextWrapping_Wrap_Description),
        ResourceType = typeof(GraphicsStrings))]
    Wrap,

    /// <summary>Lines end at the length of the box, and the letters shrink until all lines are inside the box.</summary>
    [Display(Name = nameof(GraphicsStrings.TextWrapping_ShrinkToBox),
        Description = nameof(GraphicsStrings.TextWrapping_ShrinkToBox_Description), ResourceType = typeof(GraphicsStrings))]
    ShrinkToBox,

    /// <summary>Lines end at the length of the box, and the letters shrink until there are no more lines than allowed.</summary>
    [Display(Name = nameof(GraphicsStrings.TextWrapping_ShrinkToLines),
        Description = nameof(GraphicsStrings.TextWrapping_ShrinkToLines_Description), ResourceType = typeof(GraphicsStrings))]
    ShrinkToLines,
}
