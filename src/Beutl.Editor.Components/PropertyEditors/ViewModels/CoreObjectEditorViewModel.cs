using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Serialization;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public interface ICoreObjectEditorViewModel : IServiceProvider, IPresenterEditorViewModel
{
    string Header { get; }

    ReactivePropertySlim<string?> Description { get; }

    ReactivePropertySlim<string?> HoverInfo { get; }

    IReadOnlyReactiveProperty<CoreObject?> Value { get; }

    ReadOnlyReactivePropertySlim<PropertiesEditorViewModel?> Properties { get; }

    ReactivePropertySlim<bool> IsExpanded { get; }

    ReadOnlyReactivePropertySlim<bool> CanEdit { get; }

    ReadOnlyReactivePropertySlim<bool> IsNull { get; }

    ReadOnlyReactivePropertySlim<string?> CurrentTargetName { get; }

    IReadOnlyReactiveProperty<bool> CanCopy { get; }

    IReadOnlyReactiveProperty<bool> CanPaste { get; }

    IPropertyAdapter PropertyAdapter { get; }

    void SetNewInstance(Type type);

    void SetNewInstance(Type type, string? libraryItemId);

    void SetNull();
}

public sealed class CoreObjectEditorViewModel<T> : PropertyEditorViewModel<T>, ICoreObjectEditorViewModel, IFallbackObjectViewModel, IObjectEditorCommands
    where T : CoreObject
{
    private JsonObject? _pendingChildJson;

    public CoreObjectEditorViewModel(IPropertyAdapter<T> property)
        : base(property)
    {
        IsNull = property.GetObservable()
            .Select(x => x == null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        Value = property.GetObservable()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        Properties = IsExpanded
            .Where(expanded => expanded)
            .Take(1)
            .SelectMany(_ => Value.CombineLatest(ObserveExtensionProvider()))
            .Select(t => t.First != null ? new PropertiesEditorViewModel(t.First, t.Second, PropertiesEditorViewModel.SurfaceOf(this)) : null)
            .DisposePreviousValue()
            .Do(AcceptProperties)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        (IsPresenter, CurrentTargetName) = PresenterEditorHelper.ObservePresenter<T>(Value, Disposables);

        IsFallback = Value.Select(v => v is IFallback)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        CanCopy = Value.Select(v => v is T and not IFallback)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        ActualTypeName = Value.Select(FallbackHelper.GetTypeName)
            .ToReadOnlyReactivePropertySlim(Strings.Unknown)
            .DisposeWith(Disposables);

        FallbackMessage = Value.Select(FallbackHelper.GetFallbackMessage)
            .ToReadOnlyReactivePropertySlim(UndisplayableDataStrings.NeedsUnknownExtension)
            .DisposeWith(Disposables);
    }

    public ReadOnlyReactivePropertySlim<T?> Value { get; }

    public IReadOnlyReactiveProperty<bool> CanCopy { get; }

    public ReactivePropertySlim<bool> CanPaste { get; } = new();

    IReadOnlyReactiveProperty<bool> ICoreObjectEditorViewModel.CanPaste => CanPaste;

    DataFormat<string>? IObjectEditorCommands.PasteFormat => BeutlDataFormats.EngineObject;

    public ReadOnlyReactivePropertySlim<PropertiesEditorViewModel?> Properties { get; }

    public ReactivePropertySlim<bool> IsExpanded { get; } = new();

    public ReadOnlyReactivePropertySlim<bool> IsNull { get; }

    public ReadOnlyReactivePropertySlim<bool> IsPresenter { get; }

    public ReadOnlyReactivePropertySlim<string?> CurrentTargetName { get; }

    IReadOnlyReactiveProperty<CoreObject?> ICoreObjectEditorViewModel.Value => Value;

    public IReadOnlyReactiveProperty<bool> IsFallback { get; }

    public IReadOnlyReactiveProperty<string> ActualTypeName { get; }

    public IReadOnlyReactiveProperty<string> FallbackMessage { get; }

    public IObservable<IFallback?> GetFallback() => Value.Select(value => value as IFallback);

    public IObservable<string?> GetJsonString() => FallbackHelper.GetFallbackJson(Value);

    public void SetJsonString(string? str)
    {
        T? previous = Value.Value;
        SetValue(previous, FallbackHelper.DeserializeInstance<T>(str));
    }

    public void SetNull()
    {
        SetValue(Value.Value, null);
    }

    public void SetNewInstance(Type type)
        => SetNewInstance(type, null);

    public void SetNewInstance(Type type, string? libraryItemId)
    {
        if (LibraryItemFactory.CreateInstance(this.GetService<LibraryService>(), libraryItemId, type) is T typed)
        {
            SetValue(Value.Value, typed);
        }
    }

    public ICoreSerializable? GetCopyTarget()
        => Value.Value is T obj and not IFallback ? obj : null;

    public IReadOnlyReactiveProperty<bool> CanSaveAsTemplate => CanCopy;

    Type? IObjectEditorCommands.TemplateBaseType => typeof(T);

    public ICoreSerializable? GetTemplateTarget() => GetCopyTarget();

    public bool ApplyTemplate(ObjectTemplateItem template)
    {
        // SetValue checks the value it replaces.
        if (!CanReplaceContent) return false;
        if (template.CreateInstance() is not T instance) return false;
        IsExpanded.Value = true;
        SetValue(GetEditingValue(), instance, CommandNames.ApplyTemplate);
        return true;
    }

    public bool TryPasteJson(string json)
        => GroupedEditorHelper.TryPasteJson(json, this!, IsExpanded, null);

    public void SetTarget(CoreObject? target)
    {
        if (IsDisposed) return;
        // A kept presenter has only its target replaced, so check that rather than the whole value.
        if (!CanReplace(Value.Value is IPresenter<T> kept ? kept.Target.Value : Value.Value)) return;

        if (Value.Value is not IPresenter<T> presenter)
        {
            Type? presenterType = PresenterTypeAttribute.GetPresenterType(PropertyAdapter.PropertyType);
            if (presenterType == null) return;
            if (Activator.CreateInstance(presenterType) is not IPresenter<T> p) return;

            presenter = p;
            PlacedSceneInputEdits.Prepare(this);
            PropertyAdapter.SetValue(presenter);
        }
        else
        {
            PlacedSceneInputEdits.Prepare(this);
        }

        PresenterEditorHelper.AssignTarget(presenter, target as T);

        CompleteElementRepair();
        Commit();
    }

    public IReadOnlyList<TargetObjectInfo> GetAvailableTargets()
        => TargetObjectSearchHelper.GetAvailableTargets<T>(this);

    private void AcceptProperties(PropertiesEditorViewModel? obj)
    {
        NestedEditorContextHelper.AcceptChildren(new ChildVisitor(this), null, obj);
        if (obj is not null && _pendingChildJson is { } pending)
        {
            _pendingChildJson = null;
            obj.ReadFromJson(pending);
        }
    }

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (visitor is IServiceProvider)
        {
            AcceptProperties(Properties.Value);
        }
    }

    public override void ReadFromJson(JsonObject json)
    {
        base.ReadFromJson(json);
        _pendingChildJson = NestedEditorContextHelper.ReadLazyNestedJson(json, IsExpanded, () => Properties.Value);
    }

    public override void WriteToJson(JsonObject json)
    {
        base.WriteToJson(json);
        NestedEditorContextHelper.WriteLazyNestedJson(json, IsExpanded.Value, Properties.Value, _pendingChildJson);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Properties.Value?.Dispose();
    }
}
