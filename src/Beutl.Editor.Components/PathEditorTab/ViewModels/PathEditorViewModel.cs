using Beutl.Composition;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PathEditorTab.Services;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;

namespace Beutl.Editor.Components.PathEditorTab.ViewModels;

public sealed class PathEditorViewModel : IDisposable, IPathEditorContext
{
    private readonly CompositeDisposable _disposables = [];
    private readonly IEditorClock _clock;
    private readonly Scene _scene;

    public PathEditorViewModel(IEditorContext editorContext, IPreviewPlayer player)
    {
        EditorContext = editorContext;
        _clock = editorContext.GetRequiredService<IEditorClock>();
        _scene = editorContext.GetRequiredService<Scene>();

        SceneWidth = _scene
            .FrameSize.GetObservable()
            .Select(v => v.Width)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        var chain = PathFigureContextChain.Create(FigureContext, _disposables);
        Context = chain.Context;
        Geometry = chain.Geometry;
        PathGeometry = chain.PathGeometry;
        PathFigure = chain.PathFigure;
        Element = chain.Element;
        Drawable = Geometry
            .Select(v => v?.FindHierarchicalParent<Drawable>())
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        var drawableResource = Drawable
            .SwitchToEngineVersionedResource(
                _clock.CurrentTime,
                (o, c) => o.ToResource(c),
                EditorContext.GetRequiredService<FontManager>(),
                ExtensionGuard.FindService<DecoderRegistry>(EditorContext)
            )
            .Publish(null)
            .RefCount();

        GeometryResource = drawableResource
            .CombineLatest(Geometry, (handle, geometry) =>
                handle?.Project(resource =>
                    resource switch
                    {
                        GeometryShape.Resource shape => shape.Data as PathGeometry.Resource,
                        TextBlock.Resource text => FindTextPath(text.FilterEffect, geometry),
                        _ => null,
                    }
                )
            )
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        Matrix = drawableResource
            .CombineLatest(Geometry, (handle, geometry) =>
                handle?.Read(resource => CalculateMatrix(resource, geometry), Graphics.Matrix.Identity)
                ?? Graphics.Matrix.Identity
            )
            .ToReadOnlyReactiveProperty()
            .DisposeWith(_disposables);
        AvaMatrix = Matrix.Select(v => v.ToAvaMatrix()).ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);

        IsVisible = _clock
            .CurrentTime.CombineLatest(
                Element
                    .Select(e =>
                        e?.Start.GetObservable()
                            .CombineLatest(e.Length.GetObservable())
                            .Select(t => new TimeRange(t.First, t.Second))
                        ?? Observable.ReturnThenNever<TimeRange>(default)
                    )
                    .Switch()
            )
            .Select(t => t.Second.Contains(t.First))
            .CombineLatest(player.IsPlaying, Context)
            .Select(t => t.First && !t.Second && t.Third != null)
            .ToReadOnlyReactiveProperty()
            .DisposeWith(_disposables);

        IsClosed = PathFigure
            .Select(g =>
                g?.IsClosed.SubscribeEngineProperty(g, _clock.CurrentTime) ?? Observable.ReturnThenNever(false)
            )
            .Switch()
            .ToReadOnlyReactiveProperty()
            .DisposeWith(_disposables);

        FigureContext.Subscribe(_ => SelectedOperation.Value = null).DisposeWith(_disposables);
    }

    private Matrix CalculateMatrix(Drawable.Resource drawable, Geometry? editedGeometry = null)
    {
        Size frameSize = _scene.FrameSize.Value.ToSize(1);
        if (drawable is TextBlock.Resource text && FindTextPath(text.FilterEffect, editedGeometry) is { } path)
        {
            Matrix pathTransform = path.Transform?.Matrix ?? Graphics.Matrix.Identity;
            return pathTransform * text.GetTransformMatrix(frameSize, text.Measure(frameSize));
        }

        Matrix matrix = Graphics.Matrix.Identity;

        // Same transform as Shape's rendering.
        if (drawable is GeometryShape.Resource { Data: PathGeometry.Resource geometry } shape)
        {
            Size size = geometry.Bounds.Size;

            if (shape.Pen != null)
            {
                float thickness = PenHelper.GetRealThickness(shape.Pen.StrokeAlignment, shape.Pen.Thickness);
                size = size.Inflate(thickness);

                matrix *= Graphics.Matrix.CreateTranslation(thickness, thickness);
            }

            Matrix mat = drawable.GetTransformMatrix(frameSize, size);
            matrix *= mat;
        }

        return matrix;
    }

    private static PathGeometry.Resource? FindTextPath(FilterEffect.Resource? effect, Geometry? geometry)
    {
        if (geometry is null)
            return null;

        if (
            effect is TextOnPathEffect.Resource { Path: PathGeometry.Resource path }
            && ReferenceEquals(path.GetOriginal(), geometry)
        )
            return path;

        if (effect is FilterEffectGroup.Resource group)
        {
            foreach (FilterEffect.Resource child in group.Children)
            {
                if (FindTextPath(child, geometry) is { } childPath)
                    return childPath;
            }
        }

        return null;
    }

    public IEditorContext EditorContext { get; }

    public IReactiveProperty<IPathFigureEditorContext?> FigureContext { get; } =
        new ReactiveProperty<IPathFigureEditorContext?>();

    public ReadOnlyReactivePropertySlim<IGeometryEditorContext?> Context { get; }

    public ReadOnlyReactivePropertySlim<Geometry?> Geometry { get; }

    public IReadOnlyReactiveProperty<PathGeometry?> PathGeometry { get; }

    public IReadOnlyReactiveProperty<PathFigure?> PathFigure { get; }

    public IReadOnlyReactiveProperty<Element?> Element { get; }

    public ReadOnlyReactivePropertySlim<Drawable?> Drawable { get; }

    public ReadOnlyReactivePropertySlim<EngineResourceHandle<PathGeometry.Resource>?> GeometryResource { get; }

    public ReadOnlyReactiveProperty<Matrix> Matrix { get; }

    public ReadOnlyReactivePropertySlim<Avalonia.Matrix> AvaMatrix { get; }

    public ReadOnlyReactivePropertySlim<int> SceneWidth { get; }

    public IReactiveProperty<PathSegment?> SelectedOperation { get; } = new ReactiveProperty<PathSegment?>();

    public ReadOnlyReactiveProperty<bool> IsVisible { get; }

    public IReadOnlyReactiveProperty<bool> IsClosed { get; }

    public IReactiveProperty<bool> Symmetry { get; } = new ReactiveProperty<bool>(true);

    public IReactiveProperty<bool> Asymmetry { get; } = new ReactiveProperty<bool>(false);

    public IReactiveProperty<bool> Separately { get; } = new ReactiveProperty<bool>(false);

    public void StartEdit(Shape shape, IGeometryEditorContext context, Avalonia.Point point)
    {
        // 図形の編集用エディターを展開する。
        context.ExpandForEditing();

        var shapeResource = shape.ToResource(
            new CompositionContext(_clock.CurrentTime.Value)
            {
                Fonts = EditorContext.GetRequiredService<FontManager>(),
                Decoders = ExtensionGuard.FindService<DecoderRegistry>(EditorContext),
            }
        );
        Avalonia.Matrix matrix = CalculateMatrix(shapeResource).ToAvaMatrix();
        if (
            matrix.TryInvert(out Avalonia.Matrix inverted)
            && shapeResource is GeometryShape.Resource { Data: PathGeometry.Resource pathData } geometryShapeResource
            && context.Value.Value is PathGeometry
        )
        {
            point = inverted.Transform(point);
            PathFigure.Resource? figure = pathData.HitTestFigure(point.ToBtlPoint(), geometryShapeResource.Pen);
            if (figure != null)
            {
                var figContext = context.FindPathFigureContext(figure.RequireOriginal());
                if (figContext != null)
                {
                    StartEdit(figContext);
                }
            }
        }
    }

    public void StartEdit(IPathFigureEditorContext context)
    {
        PathFigureContextChain.ToggleEditing(FigureContext, context);
    }

    public void Dispose()
    {
        _disposables.Dispose();
        FigureContext.Dispose();
    }
}
