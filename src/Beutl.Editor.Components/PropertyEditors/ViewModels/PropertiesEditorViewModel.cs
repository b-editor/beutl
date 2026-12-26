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
        : this(obj, extensionProvider, PropertyEditorSurface.Panel) { }

    internal PropertiesEditorViewModel(
        ICoreObject obj,
        ExtensionProvider extensionProvider,
        PropertyEditorSurface surface
    )
    {
        _extensionProvider = extensionProvider;
        Surface = surface;
        Target = obj;
        if (obj is EngineObject engineObject)
        {
            InitializeEngineObject(engineObject);
        }
        else
        {
            InitializeCoreObject(obj);
        }
    }

    public PropertiesEditorViewModel(
        EngineObject obj,
        ExtensionProvider extensionProvider,
        Func<IProperty, bool> predicate
    )
        : this(obj, extensionProvider, predicate, PropertyEditorSurface.Panel) { }

    internal PropertiesEditorViewModel(
        EngineObject obj,
        ExtensionProvider extensionProvider,
        Func<IProperty, bool> predicate,
        PropertyEditorSurface surface
    )
    {
        _extensionProvider = extensionProvider;
        Surface = surface;
        Target = obj;
        InitializeEngineObject(obj, predicate);
    }

    public ICoreObject Target { get; }

    // Where the editors are shown, which decides how they look.
    internal PropertyEditorSurface Surface { get; }

    // The surface of the editors around the one that services belongs to, for the editors nested in it.
    internal static PropertyEditorSurface SurfaceOf(IServiceProvider services) =>
        services.GetService(typeof(PropertyEditorSurface)) is PropertyEditorSurface surface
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

    private void InitializeEngineObject(EngineObject obj, Func<IProperty, bool>? predicate = null)
    {
        IReadOnlyList<IProperty> displayProps = obj.GetDisplayProperties();
        var props = new List<IPropertyAdapter>(displayProps.Count);
        foreach (IProperty x in displayProps)
        {
            if (predicate is null || predicate(x))
            {
                props.Add(PropertyAdapterFactory.CreateAdapter(x, obj));
            }
        }
        AddContexts(props);
    }

    // An object without panels shows each property it registers, then Id and Name.
    private void InitializeCoreObject(ICoreObject obj)
    {
        if (obj is not CoreObject coreObject)
            return;

        List<IPropertyAdapter> props =
        [
            .. coreObject.Properties.Where(p => !coreObject.IsOwnField(p)).Select(CreateAdapter),
        ];
        props.AddRange(coreObject.Properties.Where(coreObject.IsOwnField).Select(CreateAdapter));
        AddContexts(props);

        IPropertyAdapter CreateAdapter(IProperty property) =>
            CoreObjectPropertyEditorBuilder.CreateAdapter(property, coreObject);
    }

    private void AddContexts(List<IPropertyAdapter> props)
    {
        Properties.EnsureCapacity(props.Count);
        CoreObjectPropertyEditorBuilder.CreateContexts(props, _extensionProvider, Properties.Add, Surface);
    }
}
