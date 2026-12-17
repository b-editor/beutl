using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

public enum ToneMappingOperator
{
    [Display(Name = nameof(SettingsStrings.ToneMappingMode_Reinhard), ResourceType = typeof(SettingsStrings))]
    Reinhard,

    [Display(Name = nameof(SettingsStrings.ToneMappingMode_ACES), ResourceType = typeof(SettingsStrings))]
    Aces,

    [Display(Name = nameof(SettingsStrings.ToneMappingMode_Hable), ResourceType = typeof(SettingsStrings))]
    Hable,
}
