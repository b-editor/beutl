using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Beutl.Media;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using AM = Avalonia.Media;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public class GradientStopsEditorViewModel : PropertyEditorViewModel<ICoreList<GradientStop>>
{
    private readonly IDisposable? _displayStopsRevoker;
    private IDisposable? _disposable;

    public GradientStopsEditorViewModel(IPropertyAdapter<ICoreList<GradientStop>> property)
        : base(property)
    {
        if (property.GetEngineProperty()?.GetOwnerObject() is GradientBrush brush)
            _displayStopsRevoker = brush.ObserveDisplayStops(CurrentTime, stops => DisplayStops.Value = stops);

        Value = property.GetObservable()!.ToReadOnlyReactivePropertySlim().DisposeWith(Disposables)!;

        Value
            .Subscribe(v =>
            {
                _disposable?.Dispose();

                var t = v.ToAvaGradientStopsSync(CurrentTime);
                _disposable = t.Item2;
                Stops.Value = t.Item1;
            })
            .DisposeWith(Disposables);
    }

    public ReadOnlyReactivePropertySlim<ICoreList<GradientStop>> Value { get; }

    public ReactivePropertySlim<AM.GradientStops> Stops { get; } = new();

    // How the stops mix. Stops in a list no brush owns show as they are.
    public ReactivePropertySlim<AM.GradientStops?> DisplayStops { get; } = new();

    public ReactivePropertySlim<AM.GradientStop?> SelectedItem { get; } = new();

    // The slider remains available in a node, with expandable per-stop properties for wiring.
    public ReactivePropertySlim<ListEditorViewModel<GradientStop?>?> NodeItems { get; } = new();

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (this.GetService<IPropertyEditorControlHost>() != null)
        {
            NodeItems.Value ??= new ListEditorViewModel<GradientStop?>(PropertyAdapter);
            NodeItems.Value.Accept(new ChildVisitor(this));
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        _disposable?.Dispose();
        _displayStopsRevoker?.Dispose();
        NodeItems.Value?.Dispose();
        NodeItems.Dispose();
    }

    public void InsertGradientStop(int index, GradientStop item) =>
        GradientStopEdits.Insert(this, Value.Value, index, item);

    public void RemoveGradientStop(int index) => GradientStopEdits.Remove(this, Value.Value, index);

    public void ConfirmeGradientStop(int oldIndex, int newIndex) =>
        GradientStopEdits.Confirm(this, Value.Value, oldIndex, newIndex);
}
