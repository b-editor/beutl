using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.PropertyAdapters;
using Beutl.Serialization;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public sealed class GeometryEditorViewModel
    : ValueEditorViewModel<Geometry?>,
        IGeometryEditorContext,
        IFallbackObjectViewModel,
        IObjectEditorCommands
{
    public GeometryEditorViewModel(IPropertyAdapter<Geometry?> property)
        : base(property)
    {
        CanCopy = Value
            .Select(v => v is Geometry and not FallbackGeometry)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        (IsFallback, ActualTypeName, FallbackMessage) = FallbackEditorHelper.ObserveFallbackInfo(Value, Disposables);

        IsGroup = Value.Select(v => v is PathGeometry).ToReadOnlyReactivePropertySlim().DisposeWith(Disposables);

        IsGroupOrNull = Value
            .Select(v => v is PathGeometry || v == null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        IsExpanded
            .SkipWhile(v => !v)
            .Take(1)
            .Subscribe(_ =>
                Value
                    .Subscribe(v =>
                    {
                        Properties.Value?.Dispose();
                        Properties.Value = null;
                        Group.Value?.Dispose();
                        Group.Value = null;

                        if (v is PathGeometry group)
                        {
                            var prop = new EnginePropertyAdapter<ICoreList<PathFigure>>(group.Figures, group);
                            Group.Value = new ListEditorViewModel<PathFigure>(prop) { IsExpanded = { Value = true } };

                            Properties.Value = new PropertiesEditorViewModel(
                                group,
                                GetExtensionProvider(),
                                p => ReferenceEquals(p, group.FillType),
                                PropertiesEditorViewModel.SurfaceOf(this)
                            );
                        }
                        else if (v is { } geometry)
                        {
                            Properties.Value = new PropertiesEditorViewModel(
                                geometry,
                                GetExtensionProvider(),
                                p => !ReferenceEquals(p, geometry.Transform),
                                PropertiesEditorViewModel.SurfaceOf(this)
                            );
                        }

                        AcceptChild();
                    })
                    .DisposeWith(Disposables)
            )
            .DisposeWith(Disposables);
    }

    public ReadOnlyReactivePropertySlim<bool> IsGroup { get; }

    public ReadOnlyReactivePropertySlim<bool> IsGroupOrNull { get; }

    public ReactivePropertySlim<bool> IsExpanded { get; } = new();

    public IReadOnlyReactiveProperty<bool> CanCopy { get; }

    public ReactivePropertySlim<bool> CanPaste { get; } = new();

    public IReadOnlyReactiveProperty<bool> CanSaveAsTemplate => CanCopy;

    Type? IObjectEditorCommands.TemplateBaseType => typeof(Geometry);

    DataFormat<string>? IObjectEditorCommands.PasteFormat => BeutlDataFormats.Geometry;

    public ReactivePropertySlim<PropertiesEditorViewModel?> Properties { get; } = new();

    public ReactivePropertySlim<ListEditorViewModel<PathFigure>?> Group { get; } = new();

    public IReadOnlyReactiveProperty<bool> IsFallback { get; }

    public IReadOnlyReactiveProperty<string> ActualTypeName { get; }

    public IReadOnlyReactiveProperty<string> FallbackMessage { get; }

    public IObservable<string?> GetJsonString() => FallbackHelper.GetFallbackJson(Value);

    public void SetJsonString(string? str)
    {
        Geometry? previous = Value.Value;
        SetValue(previous, FallbackHelper.DeserializeInstance<Geometry>(str));
    }

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        AcceptChild();
    }

    private void AcceptChild()
    {
        NestedEditorContextHelper.AcceptChildren(new Visitor(this), Group.Value, Properties.Value);
    }

    public void ChangeGeometryType(Type type)
    {
        if (Activator.CreateInstance(type) is Geometry instance)
        {
            SetValue(Value.Value, instance);
        }
    }

    public ICoreSerializable? GetCopyTarget() => Value.Value is Geometry geom and not FallbackGeometry ? geom : null;

    public ICoreSerializable? GetTemplateTarget() => GetCopyTarget();

    public bool ApplyTemplate(ObjectTemplateItem template)
    {
        // SetValue checks the value it replaces.
        if (!CanReplaceContent)
            return false;
        if (template.CreateInstance() is not Geometry instance)
            return false;
        IsExpanded.Value = true;
        SetValue(GetEditingValue(), instance, CommandNames.ApplyTemplate);
        return true;
    }

    public bool TryPasteJson(string json) => GroupedEditorHelper.TryPasteJson(json, this, IsExpanded, null);

    public void AddItem()
    {
        if (!IsElementEditable)
            return;
        if (Value.Value is PathGeometry group)
        {
            group.Figures.Add(new PathFigure());
            Commit();
        }
    }

    public void SetNull()
    {
        SetValue(Value.Value, null);
    }

    public override void ReadFromJson(JsonObject json)
    {
        base.ReadFromJson(json);
        NestedEditorContextHelper.ReadNestedJson(json, IsExpanded, () => Properties.Value, () => Group.Value);
    }

    public override void WriteToJson(JsonObject json)
    {
        base.WriteToJson(json);
        NestedEditorContextHelper.WriteNestedJson(json, IsExpanded.Value, Properties.Value, Group.Value);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Properties.Value?.Dispose();
        Group.Value?.Dispose();
    }

    public void ExpandForEditing()
    {
        if (!IsExpanded.Value)
        {
            IsExpanded.Value = true;
        }
    }

    public IPathFigureEditorContext? FindPathFigureContext(PathFigure figure)
    {
        return Group
                .Value?.Items.FirstOrDefault(v => v.Context is PathFigureEditorViewModel f && f.Value.Value == figure)
                ?.Context as IPathFigureEditorContext;
    }

    public IGeometryEditorContext? CreateDetached(IPropertyEditorContextVisitor services)
    {
        if (IsDisposed)
            return null;

        var detached = new GeometryEditorViewModel(PropertyAdapter);
        detached.Accept(services);
        return detached;
    }

    private sealed record Visitor(GeometryEditorViewModel Obj) : IServiceProvider, IPropertyEditorContextVisitor
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(GeometryEditorViewModel))
                return Obj;

            return Obj.GetService(serviceType);
        }

        public void Visit(IPropertyEditorContext context) { }
    }
}
