using Beutl.Audio;
using Beutl.Editor.Components.Clipping;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

// What a property panel shows of one object: its properties as fields, in sections. The first section holds what the
// object is about, then come the groups its properties name, and last where it is, how it looks and its effects.
internal sealed class ObjectFieldsViewModel : IServiceProvider, IPropertyEditorContextVisitor, IDisposable
{
    private readonly List<IPropertyEditorContext> _contexts = [];
    private readonly List<PropertySectionViewModel> _sections;
    private readonly IProperty[] _ownInputs;
    private readonly Element? _element;
    private readonly SoundClippingViewModel? _clipping;
    private readonly CompositeDisposable _optionalEditors = [];
    private IServiceProvider _services;
    private bool _isDisposed;

    public ObjectFieldsViewModel(EngineObjectPropertyViewModel owner) : this(owner.Model, owner)
    {
        Owner = owner;
    }

    public ObjectFieldsViewModel(ICoreObject target, IServiceProvider services)
    {
        Target = target;
        _services = services;
        CoreObjectPropertyEditorBuilder.CreateContexts(
            PropertiesEditorViewModel.CreateAdapters(target),
            this.GetRequiredService<Beutl.Api.Services.ExtensionProvider>(),
            context =>
            {
                _contexts.Add(context);
                context.Accept(this);
            },
            PropertyEditorSurface.Field);
        // The marks are those of one sound, so several elements have no such row.
        if (target is Sound sound && this.GetService<IPropertyEditorMirror>() is null)
            _clipping = new SoundClippingViewModel(sound, this);
        _sections = CreateSections();
        _ownInputs = [.. _contexts.SelectMany(EngineObjectPropertyViewModel.GetEngineProperties).Where(IsOwnInput)];
        foreach (IProperty property in _ownInputs) property.Edited += OnOwnInputEdited;
        // Without its portal the element is no longer a group.
        if (_ownInputs.Length > 0) _element = this.GetService<Element>();
        if (_element is not null) _element.Objects.CollectionChanged += OnOwnInputEdited;
        UpdateSections();
        foreach (IOptionalEditor editor in _contexts.OfType<IOptionalEditor>())
            _optionalEditors.Add(editor.HasContent.Skip(1).Subscribe(_ => UpdateSections()));
        if (_clipping is not null)
            _optionalEditors.Add(_clipping.HasContent.Skip(1).Subscribe(_ => UpdateSections()));
    }

    public ICoreObject Target { get; }

    // The object in the element panel, or null for one that is shown elsewhere.
    public EngineObjectPropertyViewModel? Owner { get; }

    public CoreList<PropertySectionViewModel> Sections { get; } = [];

    // The editors of all sections, in the order of the object's properties.
    public IReadOnlyList<IPropertyEditorContext> Contexts => _contexts;

    // The field or row that shows target's propertyName, or null when the panel has none for it.
    public IPropertyEditorContext? Find(CoreObject target, string? propertyName)
        => ReferenceEquals(target, Target) && propertyName is null
            ? null
            : Sections.Select(section => section.Find(target, propertyName)).FirstOrDefault(found => found is not null);

    // Lets the editors take their services from there, from now on.
    public void TakeServicesFrom(IServiceProvider services)
    {
        _services = services;
        foreach (IPropertyEditorContext context in _contexts)
            context.Accept(this);
        foreach (PlacementSectionViewModel placement in _sections.OfType<PlacementSectionViewModel>())
            placement.TakeServices();
        foreach (PlacedSceneInputsSectionViewModel inputs in _sections.OfType<PlacedSceneInputsSectionViewModel>())
            inputs.TakeServices();
    }

    // The editors nested in the fields are shown as fields too, so they ask for the surface.
    public object? GetService(Type serviceType)
        => serviceType == typeof(PropertyEditorSurface) ? PropertyEditorSurface.Field : _services.GetService(serviceType);

    public void Visit(IPropertyEditorContext context)
    {
    }

    public void Dispose()
    {
        _isDisposed = true;
        _optionalEditors.Dispose();
        foreach (IProperty property in _ownInputs) property.Edited -= OnOwnInputEdited;
        if (_element is not null) _element.Objects.CollectionChanged -= OnOwnInputEdited;
        Sections.Clear();
        foreach (PropertySectionViewModel section in _sections)
            section.Dispose();
        foreach (IPropertyEditorContext context in _contexts)
            context.Dispose();
        _clipping?.Dispose();
        _contexts.Clear();
    }

    // The same change can have closed the panel of the object just before.
    private void OnOwnInputEdited(object? sender, EventArgs e)
    {
        if (!_isDisposed) UpdateSections();
    }

    private bool IsOwnInput(IProperty property)
        => Target is IFlowInputOperator input && FlowInputDiagnostics.IsOwnInput(input, property);

    // The elements in a group are what its object works on. A property for the same in the object itself has a field only
    // while it holds something, as older projects and agents leave it.
    private void UpdateSections()
    {
        IProperty[] unused = _element is not null && GroupElement.Of(_element) is not null
            ? [.. _ownInputs.Where(property => property is IListProperty { Count: 0 }
                                               || (property is not IListProperty && property.Value is null && property is not IExpressionProperty { HasExpression: true }))]
            : [];
        foreach (FieldsSectionViewModel section in _sections.OfType<FieldsSectionViewModel>())
        {
            section.Show(context => context is not IOptionalEditor { HasContent.Value: false }
                                    && !EngineObjectPropertyViewModel.GetEngineProperties(context).Any(unused.Contains));
        }
        Sections.Update([.. _sections.Where(section => section is not FieldsSectionViewModel { Fields.Count: 0 })]);
    }

    // The row that tells of clipping is below the one with the volume, which the speed shares.
    private List<IPropertyEditorContext> WithClipping(IEnumerable<IPropertyEditorContext> fields)
    {
        List<IPropertyEditorContext> result = [.. fields];
        if (_clipping is null || Target is not Sound sound) return result;

        int above = result.FindLastIndex(field => EngineObjectPropertyViewModel.GetEngineProperties(field)
            .Any(property => property == sound.Gain || property == sound.Speed));
        if (above >= 0) result.Insert(above + 1, _clipping);
        return result;
    }

    private List<PropertySectionViewModel> CreateSections()
    {
        var sections = new List<PropertySectionViewModel>();
        var placement = new List<IPropertyEditorContext>();
        var appearance = new List<IPropertyEditorContext>();
        var effects = new List<IPropertyEditorContext>();
        foreach (IGrouping<string?, IPropertyEditorContext> group in _contexts
                     .GroupBy(context => CoreObjectPropertyEditorBuilder.GetDisplayAttribute(context)?.GroupName)
                     // The properties without a group come first, wherever they are declared.
                     .OrderBy(group => group.Key is not null))
        {
            List<IPropertyEditorContext>? shared = group.Key switch
            {
                nameof(GraphicsStrings.Transform) => placement,
                nameof(GraphicsStrings.Fill) or nameof(GraphicsStrings.Stroke) or nameof(GraphicsStrings.Appearance)
                    => appearance,
                nameof(GraphicsStrings.FilterEffect) or nameof(AudioStrings.AudioEffect) => effects,
                _ => null,
            };
            if (shared is not null)
            {
                shared.AddRange(group);
                continue;
            }

            // An editor with a title of its own is a section below that of its group.
            ILookup<bool, IPropertyEditorContext> hasOwnTitle = group.ToLookup(context => context is ISectionEditorViewModel);
            if (hasOwnTitle[false].Any())
                sections.Add(new FieldsSectionViewModel(GroupName(group.First()), WithClipping(hasOwnTitle[false])));
            foreach (IPropertyEditorContext titled in hasOwnTitle[true])
                sections.Add(new FieldsSectionViewModel(null, [titled]));
        }

        // What a placed scene is given comes right after which scene it is. Several placements have no values in common yet.
        if (Target is IScenePlacement placed && this.GetService<IPropertyEditorMirror>() is null)
        {
            var inputs = new PlacedSceneInputsSectionViewModel(placed, this);
            inputs.FieldsChanged += (_, _) =>
            {
                if (!_isDisposed) UpdateSections();
            };
            sections.Add(inputs);
        }

        if (placement.OfType<TransformEditorViewModel>().FirstOrDefault() is { } transform)
            sections.Add(new PlacementSectionViewModel(GraphicsStrings.Placement, transform, placement.Where(context => context != transform)));
        else if (placement.Count > 0)
            sections.Add(new FieldsSectionViewModel(GraphicsStrings.Placement, placement));

        // The fill first, then the stroke, and last what applies to both.
        if (appearance.Count > 0)
        {
            sections.Add(new FieldsSectionViewModel(GraphicsStrings.Appearance,
            [
                .. appearance.OrderBy(context => CoreObjectPropertyEditorBuilder.GetDisplayAttribute(context)?.GroupName switch
                {
                    nameof(GraphicsStrings.Fill) => 0,
                    nameof(GraphicsStrings.Stroke) => 1,
                    _ => 2,
                }),
            ]));
        }

        if (effects is [IObjectListEditorViewModel list])
            sections.Add(new ObjectListSectionViewModel(GraphicsStrings.Effects, list));
        else if (effects.Count > 0)
            sections.Add(new FieldsSectionViewModel(GraphicsStrings.Effects, effects));
        return sections;

        static string? GroupName(IPropertyEditorContext context)
            => CoreObjectPropertyEditorBuilder.GetDisplayAttribute(context)?.GetGroupName();
    }
}
