using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Audio.Effects.Equalizer;

/// <summary>
/// Defines the types of BiQuad filters.
/// </summary>
public enum BiQuadFilterType
{
    /// <summary>
    /// Low-pass filter - passes frequencies below the cutoff frequency.
    /// </summary>
    [Display(Name = nameof(AudioStrings.BiQuadFilterType_LowPass), ResourceType = typeof(AudioStrings))]
    LowPass,

    /// <summary>
    /// High-pass filter - passes frequencies above the cutoff frequency.
    /// </summary>
    [Display(Name = nameof(AudioStrings.BiQuadFilterType_HighPass), ResourceType = typeof(AudioStrings))]
    HighPass,

    /// <summary>
    /// Band-pass filter - passes frequencies around the center frequency.
    /// </summary>
    [Display(Name = nameof(AudioStrings.BiQuadFilterType_BandPass), ResourceType = typeof(AudioStrings))]
    BandPass,

    /// <summary>
    /// Notch filter - cuts frequencies around the center frequency.
    /// </summary>
    [Display(Name = nameof(AudioStrings.BiQuadFilterType_Notch), ResourceType = typeof(AudioStrings))]
    Notch,

    /// <summary>
    /// Peaking filter - adjusts the gain at the center frequency (basic equalizer filter).
    /// </summary>
    [Display(Name = nameof(AudioStrings.BiQuadFilterType_Peak), ResourceType = typeof(AudioStrings))]
    Peak,

    /// <summary>
    /// Low-shelf filter - adjusts the gain of frequencies below the cutoff frequency.
    /// </summary>
    [Display(Name = nameof(AudioStrings.BiQuadFilterType_LowShelf), ResourceType = typeof(AudioStrings))]
    LowShelf,

    /// <summary>
    /// High-shelf filter - adjusts the gain of frequencies above the cutoff frequency.
    /// </summary>
    [Display(Name = nameof(AudioStrings.BiQuadFilterType_HighShelf), ResourceType = typeof(AudioStrings))]
    HighShelf
}
