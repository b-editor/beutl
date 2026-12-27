using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Media;

public enum GradientSpreadMethod
{
    [Display(Name = nameof(GraphicsStrings.GradientSpreadMethod_Pad), ResourceType = typeof(GraphicsStrings))]
    Pad,

    [Display(Name = nameof(GraphicsStrings.GradientSpreadMethod_Reflect), ResourceType = typeof(GraphicsStrings))]
    Reflect,

    [Display(Name = nameof(GraphicsStrings.GradientSpreadMethod_Repeat), ResourceType = typeof(GraphicsStrings))]
    Repeat,

    [Display(Name = nameof(GraphicsStrings.GradientSpreadMethod_Decal), ResourceType = typeof(GraphicsStrings))]
    Decal
}
