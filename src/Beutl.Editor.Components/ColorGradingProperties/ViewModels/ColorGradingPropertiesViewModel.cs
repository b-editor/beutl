using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Graphics.Effects;

namespace Beutl.Editor.Components.ColorGradingProperties.ViewModels;

public class ColorGradingPropertiesViewModel(IReadOnlyList<IPropertyAdapter> props) : TabbedEffectPropertiesViewModel(props)
{
    public override PropertyEditorExtension Extension => ColorGradingPropertiesExtension.Instance;

    public ColorGrading? TryGetColorGrading() => Effect as ColorGrading;
}
