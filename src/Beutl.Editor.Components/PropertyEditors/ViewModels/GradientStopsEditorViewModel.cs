using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Beutl.Media;

using Reactive.Bindings;
using Reactive.Bindings.Extensions;

using AM = Avalonia.Media;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public class GradientStopsEditorViewModel : PropertyEditorViewModel<ICoreList<GradientStop>>
{
    private readonly IDisposable? _displayStopsRevoker;
    private readonly ReactivePropertySlim<GradientStopFieldsViewModel?> _selectedFields = new();
    private IDisposable? _disposable;
    private bool _showsFields;

    public GradientStopsEditorViewModel(IPropertyAdapter<ICoreList<GradientStop>> property)
        : base(property)
    {
        if (property.GetEngineProperty()?.GetOwnerObject() is GradientBrush brush)
            _displayStopsRevoker = brush.ObserveDisplayStops(CurrentTime, stops => DisplayStops.Value = stops);

        Value = property.GetObservable()!
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables)!;

        Value.Subscribe(v =>
        {
            _disposable?.Dispose();

            var t = v.ToAvaGradientStopsSync(CurrentTime);
            // An empty list can get stops, as by a Redo, while none is selected.
            _disposable = new CompositeDisposable(
                t.Item2,
                t.Item1.CollectionChangedAsObservable()
                    .Where(_ => SelectedItem.Value is null)
                    .Subscribe(_ => UpdateSelectedFields()));
            Stops.Value = t.Item1;
            UpdateSelectedFields();
        }).DisposeWith(Disposables);
        SelectedItem.Subscribe(_ => UpdateSelectedFields()).DisposeWith(Disposables);
    }

    public ReadOnlyReactivePropertySlim<ICoreList<GradientStop>> Value { get; }

    public ReactivePropertySlim<AM.GradientStops> Stops { get; } = new();

    // How the stops mix. Stops in a list no brush owns show as they are.
    public ReactivePropertySlim<AM.GradientStops?> DisplayStops { get; } = new();

    public ReactivePropertySlim<AM.GradientStop?> SelectedItem { get; } = new();

    // The values of the selected stop where they are fields below the slider, as in a node, which has ports for them.
    internal IReadOnlyReactiveProperty<GradientStopFieldsViewModel?> SelectedFields => _selectedFields;

    // Shows the values of a stop as fields, so one is always selected.
    internal void ShowFields()
    {
        _showsFields = true;
        UpdateSelectedFields();
    }

    private void UpdateSelectedFields()
    {
        if (!_showsFields) return;

        AM.GradientStops? stops = Stops.Value;
        if (stops is { Count: > 0 } && (SelectedItem.Value is not { } selected || !stops.Contains(selected)))
        {
            // Which comes back here.
            SelectedItem.Value = stops[0];
            return;
        }

        int index = SelectedItem.Value is { } shown ? stops?.IndexOf(shown) ?? -1 : -1;
        GradientStop? stop = Value.Value is { } list && index >= 0 && index < list.Count ? list[index] : null;
        if (ReferenceEquals(stop, _selectedFields.Value?.Stop)) return;

        GradientStopFieldsViewModel? previous = _selectedFields.Value;
        _selectedFields.Value = stop is null ? null : new GradientStopFieldsViewModel(this, Value.Value!, stop);
        previous?.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        _disposable?.Dispose();
        _displayStopsRevoker?.Dispose();
        _selectedFields.Value?.Dispose();
        _selectedFields.Dispose();
    }

    public void InsertGradientStop(int index, GradientStop item)
        => GradientStopEdits.Insert(this, Value.Value, index, item);

    public void RemoveGradientStop(int index)
        => GradientStopEdits.Remove(this, Value.Value, index);

    public void ConfirmeGradientStop(int oldIndex, int newIndex)
        => GradientStopEdits.Confirm(this, Value.Value, oldIndex, newIndex);

}
