using System.Text.Json.Nodes;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.PropertyAdapters;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public sealed class PropertiesEditorViewModel : IDisposable, IJsonSerializable, IPropertiesEditorViewModel
{
    private readonly ExtensionProvider _extensionProvider;

    public PropertiesEditorViewModel(ICoreObject obj, ExtensionProvider extensionProvider)
        : this(obj, extensionProvider, PropertyEditorSurface.Panel)
    {
    }

    internal PropertiesEditorViewModel(ICoreObject obj, ExtensionProvider extensionProvider, PropertyEditorSurface surface)
    {
        _extensionProvider = extensionProvider;
        Surface = surface;
        Target = obj;
        AddContexts(CreateAdapters(obj));
    }

    public PropertiesEditorViewModel(EngineObject obj, ExtensionProvider extensionProvider, Func<IProperty, bool> predicate)
        : this(obj, extensionProvider, predicate, PropertyEditorSurface.Panel)
    {
    }

    internal PropertiesEditorViewModel(
        EngineObject obj, ExtensionProvider extensionProvider, Func<IProperty, bool> predicate, PropertyEditorSurface surface)
    {
        _extensionProvider = extensionProvider;
        Surface = surface;
        Target = obj;
        AddContexts([.. obj.GetDisplayProperties().Where(predicate).Select(property => PropertyAdapterFactory.CreateAdapter(property, obj))]);
    }

    public ICoreObject Target { get; }

    // Where the editors are shown, which decides how they look.
    internal PropertyEditorSurface Surface { get; }

    // The surface of the editors around the one that services belongs to, for the editors nested in it.
    internal static PropertyEditorSurface SurfaceOf(IServiceProvider services)
        => services.GetService(typeof(PropertyEditorSurface)) is PropertyEditorSurface surface
            ? surface
            : PropertyEditorSurface.Panel;

    public CoreList<IPropertyEditorContext> Properties { get; } = [];

    public void Dispose()
    {
        foreach (IPropertyEditorContext item in Properties.AsSpan())
        {
            item.Dispose();
        }
    }

    public void ReadFromJson(JsonObject json)
    {
        NestedEditorContextHelper.ReadEditorArray(json, nameof(Properties), Properties);
    }

    public void WriteToJson(JsonObject json)
    {
        NestedEditorContextHelper.WriteEditorArray(json, nameof(Properties), Properties);
    }

    // Those of the properties that an editor of obj shows. An object without panels shows each property it registers, then Id
    // and Name.
    internal static List<IPropertyAdapter> CreateAdapters(ICoreObject obj) => obj switch
    {
        EngineObject engineObject => PropertyAdapterFactory.CreateAdapters(engineObject),
        CoreObject coreObject =>
        [
            .. coreObject.Properties.OrderBy(coreObject.IsOwnField)
                .Select(property => CoreObjectPropertyEditorBuilder.CreateAdapter(property, coreObject)),
        ],
        _ => [],
    };

    private void AddContexts(List<IPropertyAdapter> props)
    {
        Properties.EnsureCapacity(props.Count);
        CoreObjectPropertyEditorBuilder.CreateContexts(props, _extensionProvider, Properties.Add, Surface);
    }
}
