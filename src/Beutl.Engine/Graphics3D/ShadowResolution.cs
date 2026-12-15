using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics3D;

/// <summary>The resolution of the shadow maps of a 3D scene.</summary>
public enum ShadowResolution
{
    [Display(Name = nameof(GraphicsStrings.ShadowResolution_Low), ResourceType = typeof(GraphicsStrings))]
    Low,

    [Display(Name = nameof(GraphicsStrings.ShadowResolution_Standard), ResourceType = typeof(GraphicsStrings))]
    Standard,

    [Display(Name = nameof(GraphicsStrings.ShadowResolution_High), ResourceType = typeof(GraphicsStrings))]
    High,
}
