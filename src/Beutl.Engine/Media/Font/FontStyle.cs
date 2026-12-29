using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Media;

public enum FontStyle
{
    [Display(Name = nameof(GraphicsStrings.FontStyle_Normal), ResourceType = typeof(GraphicsStrings))]
    Normal,

    [Display(Name = nameof(GraphicsStrings.FontStyle_Italic), ResourceType = typeof(GraphicsStrings))]
    Italic,

    [Display(Name = nameof(GraphicsStrings.FontStyle_Oblique), ResourceType = typeof(GraphicsStrings))]
    Oblique
}
