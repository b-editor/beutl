using Beutl.Editor.Components.HtmlClipProperties.ViewModels;
using Beutl.Editor.Components.HtmlClipProperties.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Graphics;
using Beutl.PropertyAdapters;

namespace Beutl.Editor.Components.HtmlClipProperties;

public sealed class HtmlClipPropertiesExtension : PropertyEditorExtension
{
    public static new readonly HtmlClipPropertiesExtension Instance = new();

    protected internal override void RegisterEditors(PropertyEditorRegistry registry)
    {
        // ImplementedType throws for a list item's adapter, so match on the owner instead.
        registry.RegisterGroup(
            properties =>
            {
                if (properties.FirstOrDefault()?.GetEngineProperty()?.GetOwnerObject() is not HtmlClip clip)
                    return [];

                IPropertyAdapter[] matched =
                [
                    .. properties.Where(p =>
                    {
                        IProperty? ep = p.GetEngineProperty();
                        return ep is not null
                            && ReferenceEquals(ep.GetOwnerObject(), clip)
                            && (
                                ReferenceEquals(ep, clip.Source)
                                || ReferenceEquals(ep, clip.Width)
                                || ReferenceEquals(ep, clip.Height)
                                || ReferenceEquals(ep, clip.Variables)
                                || ReferenceEquals(ep, clip.ClipId)
                            );
                    }),
                ];

                return
                    matched.Any(p => ReferenceEquals(p.GetEngineProperty(), clip.Source))
                    && matched.Any(p => ReferenceEquals(p.GetEngineProperty(), clip.Variables))
                    ? matched
                    : [];
            },
            properties => new HtmlClipPropertiesViewModel(properties),
            context => new HtmlClipPropertiesEditor(PropertiesEditorViewModel.SurfaceOf(context))
        );
    }
}
