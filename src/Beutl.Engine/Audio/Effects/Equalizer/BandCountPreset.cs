using System.ComponentModel.DataAnnotations;

namespace Beutl.Audio.Effects.Equalizer;

public enum BandCountPreset
{
    [Display(Name = "5")]
    Bands5 = 5,

    [Display(Name = "10")]
    Bands10 = 10,

    [Display(Name = "15")]
    Bands15 = 15,

    [Display(Name = "31")]
    Bands31 = 31
}
