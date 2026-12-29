using Beutl.Editor.Components.BackgroundRemovalProperties.ViewModels;
using Beutl.Editor.Components.BackgroundRemovalProperties.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Graphics.Effects;
using Beutl.PropertyAdapters;

namespace Beutl.Editor.Components.BackgroundRemovalProperties;

public sealed class BackgroundRemovalPropertiesExtension : PropertyEditorExtension
{
    public static new readonly BackgroundRemovalPropertiesExtension Instance = new();

    protected internal override void RegisterEditors(PropertyEditorRegistry registry)
    {
        // ImplementedType throws for a list item's adapter, so match on the owner instead. The group
        // replaces every row of one effect with the state of its analysis followed by the same rows.
        registry.RegisterGroup(
            properties => properties
                .Where(property => property.GetEngineProperty()?.GetOwnerObject() is BackgroundRemoval)
                .GroupBy(property => property.GetEngineProperty()!.GetOwnerObject()!)
                // The editors of the rows are looked up here one by one again, and none of them takes the group.
                .Where(group => ((BackgroundRemoval)group.Key) is { Accuracy: var accuracy, Invert: var invert }
                    && group.Any(property => ReferenceEquals(property.GetEngineProperty(), accuracy))
                    && group.Any(property => ReferenceEquals(property.GetEngineProperty(), invert)))
                .Select(group => (IPropertyAdapter[])[.. group])
                .FirstOrDefault() ?? [],
            properties => new BackgroundRemovalPropertiesViewModel(properties),
            context => new BackgroundRemovalPropertiesEditor(PropertiesEditorViewModel.SurfaceOf(context)));
    }
}
