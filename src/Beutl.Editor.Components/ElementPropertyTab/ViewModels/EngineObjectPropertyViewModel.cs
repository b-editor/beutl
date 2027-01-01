using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.HtmlClipProperties.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

public sealed class EngineObjectPropertyViewModel : IDisposable, IPropertyEditorContextVisitor, IServiceProvider, IFallbackObjectViewModel
{
    private const string PropertiesJsonKey = "properties";
    private const string FieldsJsonKey = "fields";
    private ElementPropertyTabViewModel _parent;
    private readonly ReadOnlyReactivePropertySlim<bool> _isEyeOpen;
    private readonly IDisposable _enabledSubscription;
    private bool _isDisposed;
    private CoreList<IPropertyEditorContext?>? _properties;
    private ObjectFieldsViewModel? _fields;
    // What was saved for Properties and for Fields, until they are made.
    private JsonObject? _pendingState;
    private JsonObject? _pendingFieldsState;

    public EngineObjectPropertyViewModel(EngineObject model, ElementPropertyTabViewModel parent)
    {
        Model = model;
        _parent = parent;
        CanEdit = parent.CanEdit;
        // Removing or replacing this object stays allowed on a recovery-protected element while the
        // object holds what could not be loaded: that is how the user repairs the element.
        CanReplace = ElementEditability.ObserveRepair(
                parent.DisplayedElement.Value, model, parent.GetService(typeof(Scene)) as Scene)
            .ToReadOnlyReactivePropertySlim();
        // A fallback that saves the JSON it was read from as it is would not save turning it on or off.
        CanToggleEnabled = model is IFallback fallback && !fallback.SavesItsMembers()
            ? new ReactivePropertySlim<bool>(false)
            : CanEdit;
        _isEyeOpen = (parent.DisplayedElement.Value is { } element
                ? ElementVisibility.Observe(element, model)
                : model.IsEnabled.GetObservable())
            .ToReadOnlyReactivePropertySlim();
        IsEnabled = _isEyeOpen.ToReactiveProperty();
        _enabledSubscription = IsEnabled.Skip(1).Subscribe(v =>
        {
            if (v != _isEyeOpen.Value && (!CanToggleEnabled.Value || !SetEnabled(v)))
                IsEnabled.Value = _isEyeOpen.Value;
        });

        IsFallback = Observable.ReturnThenNever(model is IFallback)
            .ToReadOnlyReactivePropertySlim();

        ActualTypeName = Observable.ReturnThenNever(FallbackHelper.GetTypeName(model))
            .ToReadOnlyReactivePropertySlim()!;

        FallbackMessage = Observable.ReturnThenNever(FallbackHelper.GetFallbackMessage(model))
            .ToReadOnlyReactivePropertySlim()!;

        IsShown = PropertyEditorScope.ObserveShows(model).ToReadOnlyReactivePropertySlim(true);
        IsInPanel = IsShown.CombineLatest(IsAside, (shown, isAside) => shown && !isAside)
            .ToReadOnlyReactivePropertySlim();
        TypeNames = PropertyEditorScope.DescribeTypes(model);
    }

    public EngineObject Model { get; private set; }

    public ReactiveProperty<bool> IsExpanded { get; } = new(true);

    // The eye: that of the element while the element has no other object.
    public ReactiveProperty<bool> IsEnabled { get; }

    public IReadOnlyReactiveProperty<bool> CanEdit { get; }

    public IReadOnlyReactiveProperty<bool> CanToggleEnabled { get; }

    public ReadOnlyReactivePropertySlim<bool> CanReplace { get; }

    // Every property of the object as a row, for the list of all of them. Made when it is first asked for, as the panel
    // shows Fields.
    public CoreList<IPropertyEditorContext?> Properties => _properties ??= CreateProperties();

    // The object's properties as the panel shows them.
    internal ObjectFieldsViewModel Fields
    {
        get
        {
            if (_fields is null)
            {
                _fields = new ObjectFieldsViewModel(this);
                if (_pendingFieldsState is { } pending)
                    NestedEditorContextHelper.ReadEditorArray(pending, FieldsJsonKey, _fields.Contexts);
                _pendingFieldsState = null;
            }

            return _fields;
        }
    }

    public IReadOnlyReactiveProperty<bool> IsFallback { get; }

    public IReadOnlyReactiveProperty<string> ActualTypeName { get; }

    public IReadOnlyReactiveProperty<string> FallbackMessage { get; }

    // False while the object stands for objects of several elements and one of them holds none in its place.
    public ReadOnlyReactivePropertySlim<bool> IsShown { get; }

    public ReactivePropertySlim<bool> IsLastShown { get; } = new();

    // Whether the object only serves the one that the element is about (ElementKind.IsAside), which the panel leaves out. The
    // list of all properties still has it.
    public ReactivePropertySlim<bool> IsAside { get; } = new();

    public ReadOnlyReactivePropertySlim<bool> IsInPanel { get; }

    public ReactivePropertySlim<bool> IsFirstInPanel { get; } = new();

    // The names of the types of the objects this one stands for, when they are not all of its type.
    public string? TypeNames { get; }

    // What the panel calls the object.
    public string DisplayName => TypeNames ?? TypeDisplayHelpers.GetLocalizedName(Model.GetType());

    // Whether the element has other objects besides this one.
    public IReadOnlyReactiveProperty<bool> HasSiblings => _parent.HasSeveralObjects;

    // What the list of all properties is searched for.
    internal IReadOnlyReactiveProperty<string> SearchText => _parent.SearchText;

    // The rows that a search for text finds: by their names, or by those of what is nested in them where no row has the name.
    internal IReadOnlyCollection<IPropertyEditorContext?> FindRows(string text)
    {
        SearchWords words = SearchWords.Parse(text);
        if (words.IsEmpty) return Properties;

        IPropertyEditorContext?[] named = Find(isNested: false);
        return named.Length > 0 ? named : Find(isNested: true);

        IPropertyEditorContext?[] Find(bool isNested)
            => [.. Properties.Where(context => words.Match([.. Names(context, isNested)]))];
    }

    // A group has the names of its rows as well as its own.
    private static IEnumerable<string> Names(IPropertyEditorContext? context, bool isNested)
        => context switch
        {
            PropertyEditorGroupContext group => group.Properties.SelectMany(member => Names(member, isNested)).Prepend(group.GroupName),
            PropertyEditorViewModel editor => (isNested ? editor.EngineProperties.SelectMany(NestedNames) : []).Prepend(editor.Header),
            null => [],
            // An editor for several properties, such as the one that places a sound.
            _ => PropertyEditorResolver.RegistrationOf(context)?.Properties.Select(property => property.DisplayName) ?? [],
        };

    // The names of the objects that property holds, and of their properties. An object it only refers to belongs elsewhere.
    private static IEnumerable<string> NestedNames(IProperty property)
    {
        IEnumerable<EngineObject> objects = property switch
        {
            IExpressionProperty { IsReference: true } => [],
            IListProperty list => list.OfType<EngineObject>(),
            _ => property.Value is EngineObject held ? [held] : [],
        };
        return objects.SelectMany(obj => obj.GetDisplayProperties()
            .SelectMany(nested => NestedNames(nested).Prepend(Property.GetLocalizedName(nested)))
            .Prepend(TypeDisplayHelpers.GetLocalizedName(obj.GetType())));
    }

    public void RestoreState(JsonNode json)
    {
        if (json is JsonObject obj)
        {
            if (obj.TryGetPropertyValueAsJsonValue("is-expanded", out bool isExpanded))
            {
                IsExpanded.Value = isExpanded;
            }

            JsonObject? kept = _properties is null || _fields is null ? obj.DeepClone().AsObject() : null;
            if (_properties is null)
                _pendingState = kept;
            else
                NestedEditorContextHelper.ReadEditorArray(obj, PropertiesJsonKey, _properties);

            if (_fields is null)
                _pendingFieldsState = kept;
            else
                NestedEditorContextHelper.ReadEditorArray(obj, FieldsJsonKey, _fields.Contexts);
        }
    }

    public JsonNode SaveState()
    {
        var json = new JsonObject { ["is-expanded"] = IsExpanded.Value };
        if (_properties is not null)
            NestedEditorContextHelper.WriteEditorArray(json, PropertiesJsonKey, _properties);
        else if (_pendingState?[PropertiesJsonKey] is { } pending)
            json[PropertiesJsonKey] = pending.DeepClone();

        if (_fields is not null)
            NestedEditorContextHelper.WriteEditorArray(json, FieldsJsonKey, _fields.Contexts);
        else if (_pendingFieldsState?[FieldsJsonKey] is { } pendingFields)
            json[FieldsJsonKey] = pendingFields.DeepClone();
        return json;
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        if (_properties is not null)
        {
            foreach (IPropertyEditorContext? item in _properties.AsSpan())
            {
                item?.Dispose();
            }

            _properties.Clear();
        }

        _fields?.Dispose();
        _enabledSubscription.Dispose();
        IsEnabled.Dispose();
        _isEyeOpen.Dispose();
        CanReplace.Dispose();
        IsInPanel.Dispose();
        IsShown.Dispose();
        IsLastShown.Dispose();
        IsAside.Dispose();
        IsFirstInPanel.Dispose();
        if (!ReferenceEquals(CanToggleEnabled, CanEdit))
            (CanToggleEnabled as IDisposable)?.Dispose();

        Model = null!;
        _parent = null!;
    }

    // Takes the object out of the element, or the element off the timeline when it has no other.
    internal void Remove()
    {
        // Recovery protection still allows removing an object that holds what could not be loaded.
        if (_isDisposed || !CanReplace.Value) return;

        var objects = this.GetRequiredService<IElementObjectService>();
        EngineObject[] only = [.. FindTargets().Where(IsOnlyObject)];
        if (only.Length == 0 || this.GetService<Scene>() is not { } scene)
        {
            objects.Remove(Model.FindRequiredHierarchicalParent<Element>(), Model);
            return;
        }

        // Of several selected elements, some can have more objects.
        EngineObject[] others = [.. FindTargets().Except(only)];
        var structure = this.GetRequiredService<IElementStructureService>();
        var history = this.GetRequiredService<HistoryManager>();
        history.CommitPendingUnlessJoined();
        history.ExecuteInTransaction(() =>
        {
            foreach (EngineObject obj in others) objects.Remove(obj.FindRequiredHierarchicalParent<Element>(), obj);
            structure.Delete(scene, [.. only.Select(obj => obj.FindRequiredHierarchicalParent<Element>())]);
        }, CommandNames.DeleteElement);
    }

    // Returns whether anything changed.
    private bool SetEnabled(bool isEnabled)
    {
        var objects = this.GetRequiredService<IElementObjectService>();
        EngineObject[] targets = [.. FindTargets()];
        if (!targets.Any(IsOnlyObject)) return objects.SetEnabled(Model, isEnabled);

        this.GetRequiredService<HistoryManager>().ExecuteInTransaction(() =>
        {
            foreach (EngineObject obj in targets)
            {
                if (IsOnlyObject(obj))
                    ElementVisibility.Set(obj.FindRequiredHierarchicalParent<Element>(), isEnabled, this);
                else
                    objects.SetEnabled(obj, isEnabled);
            }
        }, CommandNames.ChangeElementEnabled);
        return true;
    }

    // The object, or what it stands for in each of several elements that can be edited.
    private IReadOnlyList<EngineObject> FindTargets()
        => this.GetService<MultiElementEditSession>()?.FindEditableTargets(Model) ?? [Model];

    private static bool IsOnlyObject(EngineObject obj)
        => obj.FindHierarchicalParent<Element>() is { } element && ReferenceEquals(ElementKind.FindOnlyObject(element), obj);

    private CoreList<IPropertyEditorContext?> CreateProperties()
    {
        if (_isDisposed) return [];

        var factory = this.GetRequiredService<IPropertyEditorFactory>();
        var adapters = PropertyAdapterFactory.CreateAdapters(Model);
        CoreList<IPropertyEditorContext?> properties = [.. factory.CreatePropertyEditorContexts(adapters, this)];
        if (_pendingState is { } pending)
        {
            _pendingState = null;
            NestedEditorContextHelper.ReadEditorArray(pending, PropertiesJsonKey, properties);
        }

        return properties;
    }

    public void Visit(IPropertyEditorContext context)
    {
    }

    // Returns the top-level editor that shows `target` or its `propertyName`, or null when the
    // change concerns the whole object. Nested objects (a transform, an effect, an animation and
    // its keyframes) resolve to the editor of the property that holds them. rows are those to look in, or null for all.
    internal IPropertyEditorContext? FindPropertyEditor(
        CoreObject target, string? propertyName, IEnumerable<IPropertyEditorContext?>? rows = null)
    {
        return ReferenceEquals(target, Model) && propertyName is null
            ? null
            : FindEditor(
                (rows ?? Properties).SelectMany(context => context is PropertyEditorGroupContext group ? group.Properties : [context]),
                target,
                propertyName);
    }

    // The one of editors that shows `target`'s `propertyName`, or the property that holds `target`.
    internal static IPropertyEditorContext? FindEditor(
        IEnumerable<IPropertyEditorContext?> editors, CoreObject target, string? propertyName)
    {
        foreach (IPropertyEditorContext? context in editors)
        {
            foreach (IProperty property in GetEngineProperties(context))
            {
                if (ReferenceEquals(property.GetOwnerObject(), target))
                {
                    if (property.Name == propertyName)
                        return Within(context);
                }
                else if (Holds(property.Value, target) || Holds(property.GetPropertyAnimation(), target)
                         || (property is IListProperty list && list.OfType<object>().Any(item => Holds(item, target))))
                {
                    return Within(context);
                }
            }
        }

        return null;

        IPropertyEditorContext? Within(IPropertyEditorContext? context)
            => (context as INestedFieldsEditorViewModel)?.Find(target, propertyName) ?? context;
    }

    internal static IEnumerable<IProperty> GetEngineProperties(IPropertyEditorContext? context)
    {
        if (context is ISharedEditorViewModel shared) return shared.Properties.SelectMany(GetEngineProperties);

        IEnumerable<IPropertyAdapter> adapters = context switch
        {
            PropertyEditorViewModel viewModel => viewModel.EditedProperties,
            HtmlClipPropertiesViewModel htmlClip => htmlClip.Adapters,
            IServiceProvider sp when sp.GetService(typeof(IPropertyAdapter)) is IPropertyAdapter adapter => [adapter],
            _ => [],
        };
        return adapters.Select(adapter => adapter.GetEngineProperty()).OfType<IProperty>();
    }

    internal static bool Holds(object? value, CoreObject target)
        => value is IHierarchical holder && ElementPropertyTabViewModel.IsWithin(target, holder);

    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(EngineObject))
            return Model;

        return _parent.GetService(serviceType);
    }

    public IObservable<IFallback?> GetFallback() => Observable.ReturnThenNever(Model as IFallback);

    public IObservable<string?> GetJsonString()
        => FallbackHelper.GetFallbackJson(Observable.ReturnThenNever<EngineObject?>(Model));

    public void SetJsonString(string? str)
    {
        if (_isDisposed || !CanReplace.Value) return;
        if (Model.HierarchicalParent is not Element element) return;

        int index = element.Objects.IndexOf(Model);
        if (index < 0) return;

        string message = MessageStrings.InvalidJson;
        if (str is null) throw new Exception(message);

        ObjectPasteOutcome outcome = this.GetRequiredService<IElementObjectService>()
            .PasteOver(element, index, str);
        if (outcome != ObjectPasteOutcome.Pasted)
        {
            throw new Exception(message);
        }
    }
}
