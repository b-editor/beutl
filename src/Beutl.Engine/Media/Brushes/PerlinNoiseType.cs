using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Media;

public enum PerlinNoiseType
{
    [Display(Name = nameof(GraphicsStrings.PerlinNoiseType_Turbulence), ResourceType = typeof(GraphicsStrings))]
    Turbulence,

    [Display(Name = nameof(GraphicsStrings.PerlinNoiseType_Fractal), ResourceType = typeof(GraphicsStrings))]
    Fractal
}
