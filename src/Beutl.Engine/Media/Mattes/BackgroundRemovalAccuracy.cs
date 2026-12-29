using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Media.Mattes;

/// <summary>Which model looks for the subjects, where the system has more than one.</summary>
public enum BackgroundRemovalAccuracy
{
    /// <summary>The model of the operating system where it has one, which is fast, and the one that Beutl downloads elsewhere.</summary>
    [Display(Name = nameof(GraphicsStrings.BackgroundRemovalAccuracy_Standard), ResourceType = typeof(GraphicsStrings))]
    Standard,

    /// <summary>The model that Beutl downloads, on every system.</summary>
    [Display(Name = nameof(GraphicsStrings.BackgroundRemovalAccuracy_High), ResourceType = typeof(GraphicsStrings))]
    High,
}
