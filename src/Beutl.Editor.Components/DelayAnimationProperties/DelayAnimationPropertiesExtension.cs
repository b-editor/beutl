using Beutl.Editor.Components.DelayAnimationProperties.ViewModels;
using Beutl.Editor.Components.DelayAnimationProperties.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Graphics.Effects;
using Beutl.PropertyAdapters;

namespace Beutl.Editor.Components.DelayAnimationProperties;

public sealed class DelayAnimationPropertiesExtension : PropertyEditorExtension
{
    public static new readonly DelayAnimationPropertiesExtension Instance = new();

    protected internal override void RegisterEditors(PropertyEditorRegistry registry)
    {
        // ImplementedType throws for a list item's adapter, so match on the owner instead. The group
        // replaces every row of one effect with its chart followed by the same rows.
        registry.RegisterGroup(
            properties => properties
                .Where(property => property.GetEngineProperty()?.GetOwnerObject() is DelayAnimationEffect)
                .GroupBy(property => property.GetEngineProperty()!.GetOwnerObject()!)
                // The editors of the rows are looked up here one by one again, and none of them takes the group.
                .Where(group => ((DelayAnimationEffect)group.Key) is { Delay: var delay, Order: var order }
                    && group.Any(property => ReferenceEquals(property.GetEngineProperty(), delay))
                    && group.Any(property => ReferenceEquals(property.GetEngineProperty(), order)))
                .Select(group => (IPropertyAdapter[])[.. group])
                .FirstOrDefault() ?? [],
            properties => new DelayAnimationPropertiesViewModel(properties),
            context => new DelayAnimationPropertiesEditor(PropertiesEditorViewModel.SurfaceOf(context)));
    }
}
