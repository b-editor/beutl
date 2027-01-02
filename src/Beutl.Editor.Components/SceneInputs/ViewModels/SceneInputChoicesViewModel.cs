using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.IO;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.SceneInputs.ViewModels;

// What of an object can become inputs of the scene: the fields that the property panel has for it. What is in rows that
// open there, such as effects, is picked there.
internal sealed class SceneInputChoicesViewModel : IDisposable
{
    // How many of the properties that are changed most often come before the others.
    private const int FrequentCount = 3;

    private readonly ObjectFieldsViewModel _fields;
    private readonly CompositeDisposable _disposables = [];

    public SceneInputChoicesViewModel(IEditorContext editorContext, Element element, EngineObject target)
    {
        Element = element;
        Name = ElementKind.GetLabel(element);
        var services = new Services(editorContext, element, target);
        _fields = new ObjectFieldsViewModel(target, services);
        _disposables.Add(_fields);

        var selection = editorContext.GetRequiredService<IPropertyLinkSelection>();
        var clock = editorContext.GetRequiredService<IEditorClock>();
        SceneInputChoiceViewModel[] choices =
        [
            .. _fields.Sections.SelectMany(FieldsOf).SelectMany(field => FindRows(field, services))
                .Where(row => row.CanLinkToSceneInput() && SceneInputOperations.CanCreate(row.EngineProperties))
                .Select(row => new SceneInputChoiceViewModel(row, selection, clock)),
        ];
        Frequent = [.. choices.OrderBy(RankOf).Take(FrequentCount)];
        Others = [.. choices.Except(Frequent)];

        // An undo changes them too, and so does another time.
        editorContext.GetRequiredService<HistoryManager>().StateChanged.Select(_ => 0)
            .Merge(clock.CurrentTime.Skip(1).Select(_ => 0))
            .ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                foreach (SceneInputChoiceViewModel choice in choices) choice.Refresh();
            })
            .DisposeWith(_disposables);
    }

    public Element Element { get; }

    public string Name { get; }

    // Those changed most often first: the text or the file, the fill, the size, and then how it is shown.
    public IReadOnlyList<SceneInputChoiceViewModel> Frequent { get; }

    // In the order of the property panel.
    public IReadOnlyList<SceneInputChoiceViewModel> Others { get; }

    public bool HasOthers => Others.Count > 0;

    // Whether the element still has all of it.
    public bool IsValid => Frequent.Concat(Others).All(choice => choice.IsValid);

    public bool IsEmpty => Frequent.Count == 0;

    public void Dispose() => _disposables.Dispose();

    private static IEnumerable<IPropertyEditorContext?> FieldsOf(PropertySectionViewModel section) => section switch
    {
        FieldsSectionViewModel fields => (IEnumerable<IPropertyEditorContext?>)fields.Fields,
        PlacementSectionViewModel placement => [.. placement.Fields, placement.AlignmentX, placement.AlignmentY, placement.Origin],
        _ => [],
    };

    // A solid color goes by the name of what it fills, as in the panel, where its own field has none.
    private IEnumerable<PropertyEditorViewModel> FindRows(IPropertyEditorContext? field, Services services)
    {
        switch (field)
        {
            case ISharedEditorViewModel shared:
                return shared.Properties.SelectMany(property => FindRows(property, services));
            case BrushEditorViewModel { Value.Value: SolidColorBrush solid } fill:
                return CreateRow(solid, solid.Color, fill.HeaderWithoutUnit, services);
            case PenEditorViewModel { Value.Value: { } pen } stroke:
                return
                [
                    .. pen.Brush.Value is SolidColorBrush color ? CreateRow(color, color.Color, stroke.HeaderWithoutUnit, services) : [],
                    .. CreateRow(pen, pen.Thickness, null, services),
                ];
            // Properties that stand apart in the panel are choices of their own, unless one input still drives them together.
            case PropertyEditorViewModel { EditedProperties.Count: > 1 } joined
                when joined.IsSeparated && SceneInputOperations.FindFollowed(joined.EngineProperties) is null:
                return
                [
                    .. from property in joined.EngineProperties
                       where property.GetOwnerObject() is EngineObject
                       from row in CreateRow((EngineObject)property.GetOwnerObject()!, property, null, services)
                       where row is not IOptionalEditor { HasContent.Value: false }
                       select row,
                ];
            case PropertyEditorViewModel row:
                return [row];
            default:
                return [];
        }
    }

    private IEnumerable<PropertyEditorViewModel> CreateRow(EngineObject owner, IProperty property, string? name, Services services)
    {
        if (CoreObjectPropertyEditorBuilder.CreateRow([property], owner, services.GetService<Beutl.Api.Services.ExtensionProvider>()) is not { } row)
            return [];

        row.RowName = name;
        row.Accept(services);
        _disposables.Add(row);
        return [row];
    }

    private static int RankOf(SceneInputChoiceViewModel choice)
    {
        IProperty property = choice.Properties[0];
        if (property.ValueType == typeof(string) || property.ValueType.IsAssignableTo(typeof(IFileSource))) return 0;
        if (property.GetOwnerObject() is SolidColorBrush brush) return brush.HierarchicalParent is Pen ? 5 : 1;

        return property.Name switch
        {
            nameof(TextBlock.Size) or nameof(RectShape.Width) or nameof(RectShape.Height) => 2,
            nameof(Drawable.Opacity) => 3,
            nameof(ScaleTransform.Scale) => 4,
            _ => 5,
        };
    }

    private sealed class Services(IEditorContext editorContext, Element element, EngineObject target)
        : IServiceProvider, IPropertyEditorContextVisitor
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(Element) ? element
                : serviceType == typeof(EngineObject) ? target
                : editorContext.GetService(serviceType);

        public void Visit(IPropertyEditorContext context)
        {
        }
    }
}
