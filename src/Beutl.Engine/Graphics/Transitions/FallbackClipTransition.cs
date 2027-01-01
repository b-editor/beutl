using System.ComponentModel.DataAnnotations;
using Beutl.Language;
using Beutl.Serialization;

namespace Beutl.Graphics.Transitions;

[Display(Name = nameof(UndisplayableDataStrings.Item), ResourceType = typeof(UndisplayableDataStrings))]
public sealed partial class FallbackClipTransition : ClipTransition, IFallback;
