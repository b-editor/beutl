using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Audio.Effects;

/// <summary>Which sounds <see cref="NoiseReductionEffect"/> keeps.</summary>
public enum NoiseReductionKeep
{
    /// <summary>Voices. A model takes everything else away, music and sudden noises too.</summary>
    [Display(Name = nameof(AudioStrings.NoiseReductionKeep_VoiceOnly), Description = nameof(AudioStrings.NoiseReductionKeep_VoiceOnly_Description), ResourceType = typeof(AudioStrings))]
    VoiceOnly,

    /// <summary>Everything but steady noise.</summary>
    [Display(Name = nameof(AudioStrings.NoiseReductionKeep_OtherSounds), Description = nameof(AudioStrings.NoiseReductionKeep_OtherSounds_Description), ResourceType = typeof(AudioStrings))]
    OtherSounds,
}
