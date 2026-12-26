using Avalonia;
using Beutl.Editor.Components.Helpers;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

// The box below an element whose portal takes in the rows below it.
public sealed class ElementScopeViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private PortalObject? _model;
    private int? _shownRows;

    public ElementScopeViewModel(Element element, ElementViewModel parent)
    {
        Model = element;
        Parent = parent;
        element.Objects.Attached += OnChildrenAttached;
        element.Objects.Detached += OnChildrenDetached;
        foreach (EngineObject item in element.Objects)
        {
            if (item is PortalObject portal)
                portal.Count.ValueChanged += OnPortalCountChanged;
        }
        Update();

        Margin = parent
            .Margin.CombineLatest(parent.BorderMargin)
            .Select(t => t.First + t.Second)
            .ToReactiveProperty()
            .DisposeWith(_disposables);

        Width = parent.Width.ToReactiveProperty().DisposeWith(_disposables);

        IObservable<int> zIndex = element.ZIndex.GetObservable();
        IObservable<(int EndZIndex, int ZIndex, int Count)> zIndexTuple = zIndex
            .CombineLatest(Count)
            .Select(t => (t.First + t.Second + 1, t.First, t.Second));

        Height = zIndexTuple
            .Select(t =>
            {
                if (t.Count == 0)
                {
                    return Observable.ReturnThenNever(0d);
                }
                else
                {
                    return parent
                        .Timeline.GetTrackedLayerTopObservable(t.ZIndex)
                        .CombineLatest(parent.Timeline.GetTrackedLayerTopObservable(t.EndZIndex))
                        .Select(t => t.Second - t.First);
                }
            })
            .Switch()
            .ToReactiveProperty()
            .DisposeWith(_disposables);
    }

    public Func<
        (Thickness Margin, double Width, double Height),
        CancellationToken,
        Task
    > AnimationRequested { get; set; } = (_, _) => Task.CompletedTask;

    public ReactiveProperty<Thickness> Margin { get; }

    public ReactiveProperty<double> Width { get; }

    public ReactiveProperty<double> Height { get; }

    public ReactivePropertySlim<int> Count { get; } = new();

    public ElementViewModel Parent { get; }

    public Element Model { get; }

    // The rows of the box as the timeline shows them: a drag can change them before it ends, and an empty group has a row to
    // drop on. Null leaves them to the portal.
    internal void ShowRows(int? rows)
    {
        if (_shownRows == rows)
            return;
        _shownRows = rows;
        Update();
    }

    private void OnChildrenDetached(EngineObject obj)
    {
        if (obj is PortalObject portal)
        {
            if (ReferenceEquals(_model, portal))
            {
                Update();
            }

            portal.Count.ValueChanged -= OnPortalCountChanged;
        }
    }

    private void OnChildrenAttached(EngineObject obj)
    {
        if (obj is PortalObject portal)
        {
            if (_model == null || _model.Count.Value < portal.Count.Value)
            {
                Update();
            }

            portal.Count.ValueChanged += OnPortalCountChanged;
        }
    }

    private void OnPortalCountChanged(object? sender, PropertyValueChangedEventArgs<int> e)
    {
        // The timeline says how to show the new rows in a moment.
        _shownRows = null;
        Update();
    }

    private void Update()
    {
        int maxCount = int.MinValue;
        PortalObject? model = null;
        foreach (EngineObject item in Model.Objects)
        {
            if (item is PortalObject portal && maxCount < portal.Count.Value)
            {
                model = portal;
                maxCount = portal.Count.Value;
            }
        }

        _model = model;
        Count.Value = _shownRows ?? (model is null ? 0 : maxCount);
    }

    public void Dispose()
    {
        foreach (EngineObject item in Model.Objects)
        {
            if (item is PortalObject portal)
            {
                portal.Count.ValueChanged -= OnPortalCountChanged;
            }
        }

        Model.Objects.Attached -= OnChildrenAttached;
        Model.Objects.Detached -= OnChildrenDetached;

        _disposables.Dispose();
        Count.Dispose();
        AnimationRequested = (_, _) => Task.CompletedTask;
    }

    public async Task AnimationRequest(PrepareAnimationContext context, CancellationToken cancellationToken = default)
    {
        TimelineTabViewModel timeline = Parent.Timeline;
        var margin = new Thickness(
            Model.Start.Value.TimeToPixel(timeline.Options.Value.Scale),
            timeline.CalculateLayerTop(Model.ZIndex.Value),
            0,
            0
        );

        double width = Model.Length.Value.TimeToPixel(timeline.Options.Value.Scale);
        double height = 0;

        if (Count.Value > 0)
        {
            height = timeline.CalculateLayerTop(Model.ZIndex.Value + Count.Value + 1) - margin.Top;
        }

        Margin.Value = context.Margin;
        Width.Value = context.Width;
        Height.Value = context.Height;

        await AnimationRequested((margin, width, height), cancellationToken);
        Margin.Value = margin;
        Width.Value = width;
        Height.Value = height;
    }

    public PrepareAnimationContext PrepareAnimation()
    {
        return new PrepareAnimationContext(Margin.Value, Width.Value, Height.Value);
    }

    public record struct PrepareAnimationContext(Thickness Margin, double Width, double Height);
}
