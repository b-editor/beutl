using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics3D;

/// <summary>The shape of the bevel of an <see cref="Extrusion3D"/> across its width.</summary>
public enum ExtrusionBevelProfile
{
    /// <summary>A flat slope from the side wall to the face.</summary>
    [Display(Name = nameof(GraphicsStrings.ExtrusionBevelProfile_Chamfer), ResourceType = typeof(GraphicsStrings))]
    Chamfer,

    /// <summary>
    /// A quarter of an ellipse that bulges outward: it leaves the side wall along the wall and arrives on the face
    /// along the face.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.ExtrusionBevelProfile_Round), ResourceType = typeof(GraphicsStrings))]
    Round,
}
