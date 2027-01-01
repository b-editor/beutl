using Beutl.Editor.Components.ArrangedProperties.ViewModels;
using Beutl.Editor.Components.ArrangedProperties.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.PropertyAdapters;

namespace Beutl.Editor.Components.ArrangedProperties;

// Shows the settings of a light or a camera in the order in which they are used, and those that few need under Details.
public sealed class ArrangedPropertiesExtension : PropertyEditorExtension
{
    public static new readonly ArrangedPropertiesExtension Instance = new();

    // The editors of the rows are looked up one by one again, and one of these is never alone.
    private static readonly string[] s_signs = [nameof(Light3D.CastsShadow), nameof(Light3D.Intensity), nameof(Camera3D.Target), nameof(Camera3D.NearPlane)];

    protected internal override void RegisterEditors(PropertyEditorRegistry registry)
    {
        registry.RegisterGroup(
            properties => properties
                .Where(property => property.GetEngineProperty()?.GetOwnerObject() is Light3D or Camera3D)
                .GroupBy(property => property.GetEngineProperty()!.GetOwnerObject()!)
                .Where(group => group.Count(property => s_signs.Contains(property.GetEngineProperty()!.Name)) > 1)
                .Select(group => (IPropertyAdapter[])[.. group])
                .FirstOrDefault() ?? [],
            properties => new ArrangedPropertiesViewModel(properties),
            context => new ArrangedPropertiesEditor(PropertiesEditorViewModel.SurfaceOf(context)));
    }
}
