using Beutl.Editor.Components.CurvesProperties.ViewModels;
using Beutl.Editor.Components.CurvesProperties.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Graphics.Effects;

namespace Beutl.Editor.Components.CurvesProperties;

public sealed class CurvesPropertiesExtension : PropertyEditorExtension
{
    public static new readonly CurvesPropertiesExtension Instance = new();

    protected internal override void RegisterEditors(PropertyEditorRegistry registry)
    {
        registry.RegisterGroup(
            properties =>
            {
                IPropertyAdapter[] curves = [.. properties.Where(p => p.GetEngineProperty()?.GetOwnerObject() is Curves)];
                return curves.Length > 1 ? curves : [];
            },
            properties => new CurvesPropertiesViewModel(properties),
            context => new CurvesPropertiesEditor(PropertiesEditorViewModel.SurfaceOf(context)));
    }
}
