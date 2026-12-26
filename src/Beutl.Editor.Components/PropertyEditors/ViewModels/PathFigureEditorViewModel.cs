using System.Text.Json.Nodes;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PathEditorTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Media;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public sealed class PathFigureEditorViewModel : ValueEditorViewModel<PathFigure>, IPathFigureEditorContext
{
    private readonly ReactivePropertySlim<PathEditorViewModel?> _pathEditor = new();
    private IEditorContext? _editorContext;
    private GeometryEditorViewModel? _parentContext;

    public PathFigureEditorViewModel(IPropertyAdapter<PathFigure> property)
        : base(property)
    {
        _pathEditor.DisposeWith(Disposables);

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

                        if (v is { } group)
                        {
                            var prop = new EnginePropertyAdapter<ICoreList<PathSegment>>(group.Segments, group);
                            Group.Value = new ListEditorViewModel<PathSegment>(prop) { IsExpanded = { Value = true } };

                            Properties.Value = new PropertiesEditorViewModel(
                                group,
                                GetExtensionProvider(),
                                p => ReferenceEquals(p, group.StartPoint) || ReferenceEquals(p, group.IsClosed),
                                PropertiesEditorViewModel.SurfaceOf(this)
                            );
                        }

                        AcceptChild();
                    })
                    .DisposeWith(Disposables)
            )
            .DisposeWith(Disposables);

        EditingPath = _pathEditor
            .Select(v => v?.PathFigure ?? Observable.ReturnThenNever<PathFigure?>(null))
            .Switch()
            .CombineLatest(Value)
            .Select(t => t.First == t.Second && t.First != null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        Value
            .Select(figure =>
                Observable.Create<Avalonia.Media.Geometry?>(observer =>
                {
                    if (figure == null)
                    {
                        observer.OnNext(null);
                        return Disposable.Empty;
                    }

                    var (geometry, subscription) = figure.ToAvaGeometrySync(CurrentTime);
                    return new CompositeDisposable(subscription, geometry.Subscribe(observer));
                })
            )
            .Switch()
            .Subscribe(geometry => PreviewPath.Value = geometry)
            .DisposeWith(Disposables);
    }

    public ReactivePropertySlim<bool> IsExpanded { get; } = new();

    public ReactivePropertySlim<PropertiesEditorViewModel?> Properties { get; } = new();

    public ReactivePropertySlim<ListEditorViewModel<PathSegment>?> Group { get; } = new();

    public ReadOnlyReactivePropertySlim<bool> EditingPath { get; }

    public ReactivePropertySlim<Avalonia.Media.Geometry?> PreviewPath { get; } = new();

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        AcceptChild();
        if (visitor is IServiceProvider serviceProvider)
        {
            _parentContext = serviceProvider.GetService<GeometryEditorViewModel>();
            _pathEditor.Value = serviceProvider.GetService<PathEditorViewModel>();
            _editorContext = serviceProvider.GetService<IEditorContext>();
        }
    }

    private void AcceptChild()
    {
        NestedEditorContextHelper.AcceptChildren(new ChildVisitor(this), Group.Value, Properties.Value);
    }

    public void AddItem(Type type)
    {
        if (!IsElementEditable)
            return;
        if (Value.Value is { } group && Activator.CreateInstance(type) is PathSegment instance)
        {
            group.Segments.Add(instance);
            Commit();
        }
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

    public IGeometryEditorContext? GetParentContext() => _parentContext as IGeometryEditorContext;

    public void ExpandForEditing()
    {
        if (!IsExpanded.Value)
        {
            IsExpanded.Value = true;
        }
    }

    public int GetSegmentIndex(PathSegment segment)
    {
        return Group.Value?.List.Value?.IndexOf(segment) ?? -1;
    }

    public void RemoveSegment(int index)
    {
        Group.Value?.RemoveItem(index);
    }

    public void AddSegment(PathSegment segment)
    {
        Group.Value?.AddItem(segment);
    }

    protected override void Dispose(bool disposing)
    {
        if (_editorContext?.FindToolTab<PathEditorTabViewModel>(t => t.FigureContext.Value == this) is { } tab)
        {
            tab.FigureContext.Value = null;
        }

        if (_pathEditor.Value is { } pathEditor && pathEditor.FigureContext.Value == this)
        {
            pathEditor.FigureContext.Value = null;
        }

        PreviewPath.Value = null;

        base.Dispose(disposing);
        Properties.Value?.Dispose();
        Group.Value?.Dispose();
    }
}
