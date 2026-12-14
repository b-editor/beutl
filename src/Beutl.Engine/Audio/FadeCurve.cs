using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Audio;

/// <summary>
/// The shape of a sound's clip-edge fade envelope (<see cref="Sound.FadeIn"/> /
/// <see cref="Sound.FadeOut"/>), mapping fade progress in [0, 1] to a gain in [0, 1].
/// The same shape is used in both directions: a fade-out plays it backwards over its span.
/// </summary>
public enum FadeCurve
{
    /// <summary>
    /// Equal-power (raised-cosine style sine) curve: <c>sin(progress * π / 2)</c>.
    /// Rises faster than linear at first, which matches perceived loudness and is the
    /// standard shape for crossfades, so equal-power fades landing on top of each other
    /// keep constant perceived power.
    /// </summary>
    [Display(Name = nameof(AudioStrings.FadeCurve_EqualPower), ResourceType = typeof(AudioStrings))]
    EqualPower,

    /// <summary>Straight-line ramp: <c>gain = progress</c>.</summary>
    [Display(Name = nameof(AudioStrings.FadeCurve_Linear), ResourceType = typeof(AudioStrings))]
    Linear,

    /// <summary>
    /// Logarithmic curve: <c>ln(1 + (e - 1) * progress)</c>. Rises quickly at first and
    /// settles near the end, like a gain ramp that is linear in decibels over most of its range.
    /// </summary>
    [Display(Name = nameof(AudioStrings.FadeCurve_Logarithmic), ResourceType = typeof(AudioStrings))]
    Logarithmic,

    /// <summary>
    /// Smoothstep S-curve: <c>progress² * (3 - 2 * progress)</c>. Slow at both ends and
    /// steepest in the middle, so the fade eases in and out of the surrounding audio.
    /// </summary>
    [Display(Name = nameof(AudioStrings.FadeCurve_SCurve), ResourceType = typeof(AudioStrings))]
    SCurve,
}
