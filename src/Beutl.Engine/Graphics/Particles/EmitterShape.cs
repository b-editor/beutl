using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics.Particles;

public enum EmitterShape
{
    [Display(Name = nameof(GraphicsStrings.EmitterShape_Point), ResourceType = typeof(GraphicsStrings))]
    Point,

    [Display(Name = nameof(GraphicsStrings.EmitterShape_Line), ResourceType = typeof(GraphicsStrings))]
    Line,

    [Display(Name = nameof(GraphicsStrings.EmitterShape_Circle), ResourceType = typeof(GraphicsStrings))]
    Circle,

    [Display(Name = nameof(GraphicsStrings.EmitterShape_Box), ResourceType = typeof(GraphicsStrings))]
    Box
}
