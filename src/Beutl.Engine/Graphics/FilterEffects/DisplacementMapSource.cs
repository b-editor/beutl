using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

public enum DisplacementMapSource
{
    [Display(Name = nameof(GraphicsStrings.DisplacementMapSource_Brush), ResourceType = typeof(GraphicsStrings))]
    Brush,

    [Display(Name = nameof(GraphicsStrings.DisplacementMapSource_SceneDepth), ResourceType = typeof(GraphicsStrings))]
    SceneDepth,
}
