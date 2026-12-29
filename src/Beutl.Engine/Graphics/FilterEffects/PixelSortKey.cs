using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

public enum PixelSortKey
{
    [Display(Name = nameof(Strings.Luminance), ResourceType = typeof(Strings))]
    Luminance = 0,

    [Display(Name = nameof(Strings.Hue), ResourceType = typeof(Strings))]
    Hue = 1,

    [Display(Name = nameof(Strings.Saturation), ResourceType = typeof(Strings))]
    Saturation = 2,

    [Display(Name = nameof(Strings.Red), ResourceType = typeof(Strings))]
    Red = 3,

    [Display(Name = nameof(Strings.Green), ResourceType = typeof(Strings))]
    Green = 4,

    [Display(Name = nameof(Strings.Blue), ResourceType = typeof(Strings))]
    Blue = 5,
}
