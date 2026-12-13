using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics3D.Camera;

public enum CameraFocusMode
{
    [Display(Name = nameof(GraphicsStrings.CameraFocusMode_Target), ResourceType = typeof(GraphicsStrings))]
    Target,

    [Display(Name = nameof(GraphicsStrings.CameraFocusMode_Distance), ResourceType = typeof(GraphicsStrings))]
    Distance,
}
