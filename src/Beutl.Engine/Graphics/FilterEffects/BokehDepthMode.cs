using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

public enum BokehDepthMode
{
    [Display(Name = nameof(GraphicsStrings.BokehDepthMode_Off), ResourceType = typeof(GraphicsStrings))]
    Off,

    [Display(Name = nameof(GraphicsStrings.BokehDepthMode_SceneDepth), ResourceType = typeof(GraphicsStrings))]
    SceneDepth,
}

public enum BokehFocusMode
{
    [Display(Name = nameof(GraphicsStrings.BokehFocusMode_Camera), ResourceType = typeof(GraphicsStrings))]
    Camera,

    [Display(Name = nameof(GraphicsStrings.BokehFocusMode_Manual), ResourceType = typeof(GraphicsStrings))]
    Manual,
}
