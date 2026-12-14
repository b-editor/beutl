using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Audio.Effects;

/// <summary>Shapes the gain envelope <see cref="FadeEffect"/> applies over a fade.</summary>
public enum FadeCurve
{
    /// <summary>The gain moves in a straight line.</summary>
    [Display(Name = nameof(AudioStrings.FadeCurve_Linear), ResourceType = typeof(AudioStrings))]
    Linear,

    /// <summary>The gain follows the square of the progress: slow at first, then increasingly steep.</summary>
    [Display(Name = nameof(AudioStrings.FadeCurve_Exponential), ResourceType = typeof(AudioStrings))]
    Exponential,

    /// <summary>The gain follows a logarithm: it rises quickly at first, then levels off.</summary>
    [Display(Name = nameof(AudioStrings.FadeCurve_Logarithmic), ResourceType = typeof(AudioStrings))]
    Logarithmic,

    /// <summary>The gain follows a smoothstep (S-curve): gentle at both ends, steepest in the middle.</summary>
    [Display(Name = nameof(AudioStrings.FadeCurve_SCurve), ResourceType = typeof(AudioStrings))]
    SCurve,
}
