using System.Collections.Specialized;
using Avalonia.Media;
using Beutl.Controls;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed class LayerHeaderViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly ReactivePropertySlim<TimelineLayer?> _model = new();

    public LayerHeaderViewModel(int num, TimelineTabViewModel timeline)
    {
        Timeline = timeline;
        Height = new(timeline.LayerRowHeight.Value);
        _model.Value = timeline.Scene.Layers.FirstOrDefault(i => i.ZIndex.Value == num);

        // A header is a fixed row: Number is its index in the timeline's LayerHeaders, and it shows the
        // TimelineLayer whose ZIndex is that row. The timeline has every header look its model up again when a
        // model changes rows or is added or removed, as a layer move and its undo and redo do. Name only shows the
        // model's name; Rename changes it.
        Number = num;
        Name = _model
            .Select(i => i?.Name.GetObservable() ?? Observable.Return(num.ToString()))
            .Switch()
            .Select(s => string.IsNullOrEmpty(s) ? $"{num}" : s)
            .ToReactiveProperty($"{num}");
        Color = _model
            .Select(i => i?.Color.GetObservable() ?? Observable.ReturnThenNever(Media.Colors.Transparent))
            .Switch()
            .Select(c => c.ToAvaColor())
            .ToReactiveProperty(Colors.Transparent);

        IsLocked = ObserveLayerFlag(layer => layer.IsLocked);
        IsAudioMuted = ObserveLayerFlag(layer => layer.IsAudioMuted);
        IsVideoMuted = ObserveLayerFlag(layer => layer.IsVideoMuted);
        IsSolo = ObserveLayerFlag(layer => layer.IsSolo);

        ToggleLockCommand = new ReactiveCommand().WithSubscribe(() =>
            ToggleLayerFlag(IsLocked, (s, scene, n, v) => s.SetLocked(scene, n, v))
        );
        ToggleAudioMuteCommand = new ReactiveCommand().WithSubscribe(() =>
            ToggleLayerFlag(IsAudioMuted, (s, scene, n, v) => s.SetAudioMuted(scene, n, v))
        );
        ToggleVideoMuteCommand = new ReactiveCommand().WithSubscribe(() =>
            ToggleLayerFlag(IsVideoMuted, (s, scene, n, v) => s.SetVideoMuted(scene, n, v))
        );
        ToggleSoloCommand = new ReactiveCommand().WithSubscribe(() =>
            ToggleLayerFlag(IsSolo, (s, scene, n, v) => s.SetSolo(scene, n, v))
        );

        Height.Skip(1).Subscribe(_ => Timeline.RaiseLayerHeightChanged(this)).DisposeWith(_disposables);

        Inlines
            .ForEachItem(
                (idx, x) =>
                {
                    UpdateHeight(Timeline.LayerRowHeight.Value);
                    x.Index.Value = idx;
                },
                (_, x) =>
                {
                    UpdateHeight(Timeline.LayerRowHeight.Value);
                    x.Index.Value = -1;
                },
                () => { }
            )
            .DisposeWith(_disposables);

        Inlines.CollectionChangedAsObservable().Subscribe(OnInlinesCollectionChanged).AddTo(_disposables);
        TakesRoom = Height.Select(height => height > 0).ToReadOnlyReactivePropertySlim().AddTo(_disposables);
    }

    // A missing model reads as false: the flag is off until a TimelineLayer exists for this row.
    private ReactiveProperty<bool> ObserveLayerFlag(Func<TimelineLayer, IProperty<bool>> property)
    {
        return _model
            .Select(i => i != null ? property(i).GetObservable() : Observable.ReturnThenNever(false))
            .Switch()
            .ToReactiveProperty(false);
    }

    private void OnInlinesCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                ReindexInlines(e.NewStartingIndex);
                break;

            case NotifyCollectionChangedAction.Move:
                ReindexInlines(e.OldStartingIndex);
                ReindexInlines(e.NewStartingIndex);
                break;

            case NotifyCollectionChangedAction.Replace:
            case NotifyCollectionChangedAction.Reset:
                throw new Exception("Not supported action (Replace, Reset).");

            case NotifyCollectionChangedAction.Remove:
                ReindexInlines(e.OldStartingIndex);
                break;
        }
    }

    private void ReindexInlines(int start)
    {
        for (int i = start; i < Inlines.Count; i++)
        {
            InlineAnimationLayerViewModel item = Inlines[i];
            item.Index.Value = i;
        }
    }

    public int Number { get; }

    public TimelineTabViewModel Timeline { get; private set; }

    public ReactivePropertySlim<double> PosY { get; } = new(0);

    public ReactiveProperty<Color> Color { get; }

    public ReactiveProperty<string> Name { get; }

    public ReactiveProperty<bool> IsLocked { get; }

    public ReactiveProperty<bool> IsAudioMuted { get; }

    public ReactiveProperty<bool> IsVideoMuted { get; }

    public ReactiveProperty<bool> IsSolo { get; }

    // Whether a group holds the row.
    internal ReactivePropertySlim<bool> IsInGroup { get; } = new();

    // Whether a folded group shows the elements of the row in its bar, so that the row takes no room.
    internal ReactivePropertySlim<bool> IsHidden { get; } = new();

    // Whether the row shows. A hidden one still does while it closes up.
    internal ReadOnlyReactivePropertySlim<bool> TakesRoom { get; }

    // Below 1 while the row closes up or opens.
    internal ReactivePropertySlim<double> Opacity { get; } = new(1);

    // The room that the bar of a folded group on the row takes below it.
    internal ReactivePropertySlim<double> FoldedHeight { get; } = new();

    public ReactiveProperty<double> Height { get; }

    public CoreList<InlineAnimationLayerViewModel> Inlines { get; } = new() { ResetBehavior = ResetBehavior.Remove };

    public ReactiveCommand ToggleLockCommand { get; }

    public ReactiveCommand ToggleAudioMuteCommand { get; }

    public ReactiveCommand ToggleVideoMuteCommand { get; }

    public ReactiveCommand ToggleSoloCommand { get; }

    // Moves the layer on this header's row to newLayerNum, together with directElements, the clips on the row that
    // can move. The service moves the clips and the TimelineLayer models in one history entry. The headers stay on
    // their rows and follow the models, so neither the move nor its undo or redo has to change them.
    public LayerMovePlan MoveTo(int newLayerNum, IReadOnlyList<Element> directElements)
    {
        PosY.Value = 0;
        return Timeline
            .EditorContext.GetRequiredService<ILayerMoveService>()
            .ApplyMove(Timeline.Scene, Number, newLayerNum, directElements);
    }

    public void Dispose()
    {
        _disposables.Dispose();
        Inlines.Clear();
        Timeline = null!;
    }

    public double CalculateInlineTop(int index)
    {
        return (Timeline.LayerRowHeight.Value * index) + FoldedHeight.Value;
    }

    internal void UpdateHeight(double rowHeight) => Height.Value = GetHeight(rowHeight);

    // The height that the row has or, while a group folds, is on its way to.
    internal double GetHeight(double rowHeight) =>
        IsHidden.Value ? 0 : (rowHeight * (Inlines.Count + 1)) + FoldedHeight.Value;

    internal void SetFolding(bool isHidden, double foldedHeight)
    {
        IsHidden.Value = isHidden;
        FoldedHeight.Value = foldedHeight;
        UpdateHeight(Timeline.LayerRowHeight.Value);
    }

    public void SetColor(Color color)
    {
        // Without a model the header shows only its row's number, which must not become the layer's name: the
        // layer would keep showing it on the row a move takes it to.
        Timeline
            .EditorContext.GetRequiredService<ILayerAttributeService>()
            .SetColor(Timeline.Scene, Number, color.ToBtlColor(), string.Empty);

        // Re-sync the local TimelineLayer from the scene so Name/Color bindings track
        // the model the service just created or updated.
        ResyncModel();
    }

    // Names the layer on this header's row with the text of its name box. The name is saved on the row's
    // TimelineLayer, so it moves with the layer. Blank text, or the row's number that a layer without a name shows,
    // clears the name.
    public void Rename(string? text)
    {
        // The name box saves its text when it loses the focus, which can happen while the timeline closes, and
        // whether or not anything was typed: text that is still the name shown changes nothing.
        if (_disposables.IsDisposed || text == Name.Value)
            return;

        string name = text?.Trim() ?? string.Empty;
        if (name == $"{Number}")
            name = string.Empty;

        Timeline.EditorContext.GetRequiredService<ILayerAttributeService>().SetName(Timeline.Scene, Number, name);
        ResyncModel();
    }

    private void ToggleLayerFlag(
        ReactiveProperty<bool> flag,
        Func<ILayerAttributeService, Scene, int, bool, bool> apply
    )
    {
        bool target = !flag.Value;
        ILayerAttributeService service = Timeline.EditorContext.GetRequiredService<ILayerAttributeService>();
        apply(service, Timeline.Scene, Number, target);

        // The service may have materialized or pruned the TimelineLayer; re-sync so
        // the flag's source observable tracks the current model.
        ResyncModel();
    }

    private void ResyncModel()
    {
        _model.Value = Timeline.Scene.Layers.FirstOrDefault(l => l.ZIndex.Value == Number);
    }

    // The timeline passes the model on this header's row whenever the models change rows.
    internal void SetModel(TimelineLayer? model)
    {
        _model.Value = model;
    }
}
