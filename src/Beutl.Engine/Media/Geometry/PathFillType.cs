using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Media;

public enum PathFillType
{
    [Display(Name = nameof(GraphicsStrings.PathFillType_Winding), ResourceType = typeof(GraphicsStrings))]
    Winding = 0,

    [Display(Name = nameof(GraphicsStrings.PathFillType_EvenOdd), ResourceType = typeof(GraphicsStrings))]
    EvenOdd = 1,
}
