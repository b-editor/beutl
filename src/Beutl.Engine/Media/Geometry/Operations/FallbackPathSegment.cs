using System.ComponentModel.DataAnnotations;
using Beutl.Language;
using Beutl.Serialization;

namespace Beutl.Media;

[Display(Name = nameof(UndisplayableDataStrings.Item), ResourceType = typeof(UndisplayableDataStrings))]
public sealed partial class FallbackPathSegment : PathSegment, IFallback
{
    public partial class Resource
    {
        // A segment whose type did not load adds nothing to the path.
        public override void ApplyTo(IGeometryContext context)
        {
        }
    }
}
