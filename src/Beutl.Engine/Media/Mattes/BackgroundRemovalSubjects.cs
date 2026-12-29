using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Media.Mattes;

/// <summary>Which subjects the removal of a background keeps.</summary>
public enum BackgroundRemovalSubjects
{
    /// <summary>Every subject that the model finds.</summary>
    [Display(Name = nameof(GraphicsStrings.BackgroundRemovalSubjects_All), ResourceType = typeof(GraphicsStrings))]
    All,

    /// <summary>The subjects that clicks pick, followed through the video.</summary>
    [Display(Name = nameof(GraphicsStrings.BackgroundRemovalSubjects_Picked), ResourceType = typeof(GraphicsStrings))]
    Picked,
}
