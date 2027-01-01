using System.ComponentModel.DataAnnotations;
using Beutl.Language;
using Beutl.Serialization;

namespace Beutl.Media;

[Display(Name = nameof(UndisplayableDataStrings.Item), ResourceType = typeof(UndisplayableDataStrings))]
public sealed partial class FallbackGeometry : Geometry, IFallback;
