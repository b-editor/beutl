using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

public enum HighContrastInvertStyle
{
    [Display(Name = nameof(StatusStrings.None), ResourceType = typeof(StatusStrings))]
    NoInvert = 0,

    [Display(Name = nameof(GraphicsStrings.HighContrastInvertStyle_InvertBrightness), ResourceType = typeof(GraphicsStrings))]
    InvertBrightness = 1,

    [Display(Name = nameof(GraphicsStrings.HighContrastInvertStyle_InvertLightness), ResourceType = typeof(GraphicsStrings))]
    InvertLightness = 2
}
