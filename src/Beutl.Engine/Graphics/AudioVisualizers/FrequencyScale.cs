using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics.AudioVisualizers;

public enum FrequencyScale
{
    [Display(Name = nameof(GraphicsStrings.FrequencyScale_Linear), ResourceType = typeof(GraphicsStrings))]
    Linear,

    [Display(Name = nameof(GraphicsStrings.FrequencyScale_Logarithmic), ResourceType = typeof(GraphicsStrings))]
    Logarithmic,

    [Display(Name = nameof(GraphicsStrings.FrequencyScale_Mel), ResourceType = typeof(GraphicsStrings))]
    Mel,
}
