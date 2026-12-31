using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

public enum PixelSortDirection
{
    [Display(Name = nameof(Strings.Horizontal), ResourceType = typeof(Strings))]
    Horizontal = 0,

    [Display(Name = nameof(Strings.Vertical), ResourceType = typeof(Strings))]
    Vertical = 1,
}
