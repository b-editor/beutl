using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

public enum DisplacementMapChannel
{
    [Display(Name = nameof(Strings.GraphAlpha), ResourceType = typeof(Strings))]
    Alpha = 0,

    [Display(Name = nameof(Strings.Luminance), ResourceType = typeof(Strings))]
    Luminance = 1,

    [Display(Name = nameof(Strings.Red), ResourceType = typeof(Strings))]
    Red = 2,

    [Display(Name = nameof(Strings.Green), ResourceType = typeof(Strings))]
    Green = 3,

    [Display(Name = nameof(Strings.Blue), ResourceType = typeof(Strings))]
    Blue = 4,
}
