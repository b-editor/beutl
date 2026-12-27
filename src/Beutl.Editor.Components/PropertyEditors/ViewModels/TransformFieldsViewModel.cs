using System.Text.Json.Nodes;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Graphics;
using Beutl.Graphics.Transformation;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The transform of an object that is no drawable, such as a brush or an effect, with the point it goes about. In the element
// panel it has the fields that say where a drawable is.
internal sealed class TransformFieldsViewModel : IPropertyEditorContext, ISharedEditorViewModel, IServiceProvider
{
    private readonly TransformEditorViewModel _transform;
    private PlacementSectionViewModel? _placement;
    private IServiceProvider? _services;

    // The transform comes first, and the point after it if there is one.
    public TransformFieldsViewModel(IReadOnlyList<IPropertyAdapter> properties)
    {
        _transform = new TransformEditorViewModel((IPropertyAdapter<Transform?>)properties[0]);
        Properties =
        [
            _transform,
            .. properties.Skip(1).Select(origin => new RelativePointEditorViewModel((IPropertyAdapter<RelativePoint>)origin)),
        ];
    }

    public PropertyEditorExtension Extension => PropertyEditorExtension.Instance;

    public CoreList<IPropertyEditorContext> Properties { get; }

    // Made for the view that shows it, once there are services for its fields.
    public PlacementSectionViewModel Placement => _placement ??= new PlacementSectionViewModel(Title, _transform, Properties.Skip(1));

    // None in an object of the same name, whose heading is right above.
    private string? Title
    {
        get
        {
            IProperty property = _transform.PropertyAdapter.GetEngineProperty()!;
            string name = Property.GetLocalizedName(property);
            return property.GetOwnerObject() is { } owner && TypeDisplayHelpers.GetLocalizedName(owner.GetType()) == name ? null : name;
        }
    }

    public IPropertyEditorContext? Find(CoreObject target, string? propertyName) => Placement.Find(target, propertyName);

    // Without a transform the fields show the defaults of those it could hold.
    public void Reset()
    {
        _transform.SetNull();
        Placement.Origin?.Reset();
    }

    public object? GetService(Type serviceType) => _services?.GetService(serviceType);

    public void Accept(IPropertyEditorContextVisitor visitor)
    {
        visitor.Visit(this);
        if (visitor is not IServiceProvider services) return;

        _services = services;
        var children = new ChildVisitor(this);
        foreach (IPropertyEditorContext property in Properties)
            property.Accept(children);
        _placement?.TakeServices();
    }

    public void ReadFromJson(JsonObject json) => NestedEditorContextHelper.ReadEditorArray(json, nameof(Properties), Properties);

    public void WriteToJson(JsonObject json) => NestedEditorContextHelper.WriteEditorArray(json, nameof(Properties), Properties);

    public void Dispose()
    {
        _placement?.Dispose();
        foreach (IPropertyEditorContext property in Properties)
            property.Dispose();
    }
}
