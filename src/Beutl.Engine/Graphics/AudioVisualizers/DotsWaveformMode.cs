using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics.AudioVisualizers;

public enum DotsWaveformMode
{
    [Display(Name = nameof(GraphicsStrings.DotsWaveformMode_MinMax), ResourceType = typeof(GraphicsStrings))]
    MinMax,

    [Display(Name = nameof(Strings.Center), ResourceType = typeof(Strings))]
    Center,
}
