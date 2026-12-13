using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

public enum DepthMaskOutputMode
{
    [Display(Name = nameof(GraphicsStrings.DepthMaskOutputMode_Mask), ResourceType = typeof(GraphicsStrings))]
    Mask,

    [Display(Name = nameof(GraphicsStrings.DepthMaskOutputMode_DepthMap), ResourceType = typeof(GraphicsStrings))]
    DepthMap,
}
