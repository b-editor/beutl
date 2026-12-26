using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

// What the element panel shows of one object: its properties as fields, in sections. The first section holds what the
// object is about, then come the groups its properties name, and last where it is, how it looks and its effects.
internal sealed class ObjectFieldsViewModel : IServiceProvider, IPropertyEditorContextVisitor, IDisposable
{
    private readonly EngineObjectPropertyViewModel _owner;
    private readonly List<IPropertyEditorContext> _contexts = [];
    private readonly List<PropertySectionViewModel> _sections;
    private readonly IProperty[] _ownInputs;
    private readonly Element? _element;
    private bool _isDisposed;

    public ObjectFieldsViewModel(EngineObjectPropertyViewModel owner)
    {
        _owner = owner;
        CoreObjectPropertyEditorBuilder.CreateContexts(
            [.. PropertyAdapterFactory.CreateAdapters(owner.Model)],
            this.GetRequiredService<Beutl.Api.Services.ExtensionProvider>(),
            context =>
            {
                _contexts.Add(context);
                context.Accept(this);
            },
            PropertyEditorSurface.Field
        );
        _sections = CreateSections();
        _ownInputs = [.. _contexts.SelectMany(EngineObjectPropertyViewModel.GetEngineProperties).Where(IsOwnInput)];
        foreach (IProperty property in _ownInputs)
            property.Edited += OnOwnInputEdited;
        // Without its portal the element is no longer a group.
        if (_ownInputs.Length > 0)
            _element = this.GetService<Element>();
        if (_element is not null)
            _element.Objects.CollectionChanged += OnOwnInputEdited;
        UpdateSections();
    }

    public EngineObjectPropertyViewModel Owner => _owner;

    public CoreList<PropertySectionViewModel> Sections { get; } = [];

    // The editors of all sections, in the order of the object's properties.
    public IReadOnlyList<IPropertyEditorContext> Contexts => _contexts;

    // The field or row that shows target's propertyName, or null when the panel has none for it.
    public IPropertyEditorContext? Find(CoreObject target, string? propertyName) =>
        ReferenceEquals(target, _owner.Model) && propertyName is null
            ? null
            : Sections.Select(section => section.Find(target, propertyName)).FirstOrDefault(found => found is not null);

    // The editors nested in the fields are shown as fields too, so they ask for the surface.
    public object? GetService(Type serviceType) =>
        serviceType == typeof(PropertyEditorSurface) ? PropertyEditorSurface.Field : _owner.GetService(serviceType);

    public void Visit(IPropertyEditorContext context) { }

    public void Dispose()
    {
        _isDisposed = true;
        foreach (IProperty property in _ownInputs)
            property.Edited -= OnOwnInputEdited;
        if (_element is not null)
            _element.Objects.CollectionChanged -= OnOwnInputEdited;
        Sections.Clear();
        foreach (PropertySectionViewModel section in _sections)
            section.Dispose();
        foreach (IPropertyEditorContext context in _contexts)
            context.Dispose();
        _contexts.Clear();
    }

    // The same change can have closed the panel of the object just before.
    private void OnOwnInputEdited(object? sender, EventArgs e)
    {
        if (!_isDisposed)
            UpdateSections();
    }

    private bool IsOwnInput(IProperty property) =>
        _owner.Model is IFlowInputOperator input && FlowInputDiagnostics.IsOwnInput(input, property);

    // The elements in a group are what its object works on. A property for the same in the object itself has a field only
    // while it holds something, as older projects and agents leave it.
    private void UpdateSections()
    {
        IProperty[] unused =
            _element is not null && GroupElement.Of(_element) is not null
                ?
                [
                    .. _ownInputs.Where(property =>
                        property is IListProperty { Count: 0 }
                        || (
                            property is not IListProperty
                            && property.Value is null
                            && property is not IExpressionProperty { HasExpression: true }
                        )
                    ),
                ]
                : [];
        foreach (FieldsSectionViewModel section in _sections.OfType<FieldsSectionViewModel>())
            section.Show(context => !EngineObjectPropertyViewModel.GetEngineProperties(context).Any(unused.Contains));
        Sections.Update([.. _sections.Where(section => section is not FieldsSectionViewModel { Fields.Count: 0 })]);
    }

    private List<PropertySectionViewModel> CreateSections()
    {
        var sections = new List<PropertySectionViewModel>();
        var placement = new List<IPropertyEditorContext>();
        var appearance = new List<IPropertyEditorContext>();
        var effects = new List<IPropertyEditorContext>();
        foreach (
            IGrouping<string?, IPropertyEditorContext> group in _contexts
                .GroupBy(context => CoreObjectPropertyEditorBuilder.GetDisplayAttribute(context)?.GroupName)
                // The properties without a group come first, wherever they are declared.
                .OrderBy(group => group.Key is not null)
        )
        {
            List<IPropertyEditorContext>? shared = group.Key switch
            {
                nameof(GraphicsStrings.Transform) => placement,
                nameof(GraphicsStrings.Fill) or nameof(GraphicsStrings.Stroke) or nameof(GraphicsStrings.Appearance) =>
                    appearance,
                nameof(GraphicsStrings.FilterEffect) or nameof(AudioStrings.AudioEffect) => effects,
                _ => null,
            };
            if (shared is not null)
                shared.AddRange(group);
            else
                sections.Add(new FieldsSectionViewModel(GroupName(group.First()), [.. group]));
        }

        if (placement.OfType<TransformEditorViewModel>().FirstOrDefault() is { } transform)
            sections.Add(
                new PlacementSectionViewModel(
                    GraphicsStrings.Placement,
                    transform,
                    placement.Where(context => context != transform)
                )
            );
        else if (placement.Count > 0)
            sections.Add(new FieldsSectionViewModel(GraphicsStrings.Placement, placement));

        // The fill first, then the stroke, and last what applies to both.
        if (appearance.Count > 0)
        {
            sections.Add(
                new FieldsSectionViewModel(
                    GraphicsStrings.Appearance,
                    [
                        .. appearance.OrderBy(context =>
                            CoreObjectPropertyEditorBuilder.GetDisplayAttribute(context)?.GroupName switch
                            {
                                nameof(GraphicsStrings.Fill) => 0,
                                nameof(GraphicsStrings.Stroke) => 1,
                                _ => 2,
                            }
                        ),
                    ]
                )
            );
        }

        if (effects is [IObjectListEditorViewModel list])
            sections.Add(new ObjectListSectionViewModel(GraphicsStrings.Effects, list));
        else if (effects.Count > 0)
            sections.Add(new FieldsSectionViewModel(GraphicsStrings.Effects, effects));
        return sections;

        static string? GroupName(IPropertyEditorContext context) =>
            CoreObjectPropertyEditorBuilder.GetDisplayAttribute(context)?.GetGroupName();
    }
}
