using Beutl.Audio.Effects;
using Beutl.Editor.Components.NoiseReductionProperties.ViewModels;
using Beutl.Editor.Components.NoiseReductionProperties.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.PropertyAdapters;

namespace Beutl.Editor.Components.NoiseReductionProperties;

public sealed class NoiseReductionPropertiesExtension : PropertyEditorExtension
{
    public static new readonly NoiseReductionPropertiesExtension Instance = new();

    protected internal override void RegisterEditors(PropertyEditorRegistry registry)
    {
        // As with the background removal, the group replaces every row of one effect with the state of its model followed by the rows
        // that belong to the sounds it keeps.
        registry.RegisterGroup(
            properties => properties
                .Where(property => property.GetEngineProperty()?.GetOwnerObject() is NoiseReductionEffect)
                .GroupBy(property => property.GetEngineProperty()!.GetOwnerObject()!)
                // The editors of the rows are looked up here one by one again, and none of them takes the group.
                .Where(group => ((NoiseReductionEffect)group.Key) is { Keep: var keep, VoiceReduction: var reduction }
                    && group.Any(property => ReferenceEquals(property.GetEngineProperty(), keep))
                    && group.Any(property => ReferenceEquals(property.GetEngineProperty(), reduction)))
                .Select(group => (IPropertyAdapter[])[.. group])
                .FirstOrDefault() ?? [],
            properties => new NoiseReductionPropertiesViewModel(properties),
            context => new NoiseReductionPropertiesEditor(PropertiesEditorViewModel.SurfaceOf(context)));
    }
}
