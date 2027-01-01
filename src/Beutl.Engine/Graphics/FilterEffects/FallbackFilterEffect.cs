using System.ComponentModel.DataAnnotations;
using Beutl.Language;
using Beutl.Serialization;

namespace Beutl.Graphics.Effects;

[Display(Name = nameof(UndisplayableDataStrings.Effect), ResourceType = typeof(UndisplayableDataStrings))]
public sealed partial class FallbackFilterEffect : FilterEffect, IFallback
{
    // An effect whose type did not load leaves what it is applied to as it is.

    public new partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
        }
    }
}
