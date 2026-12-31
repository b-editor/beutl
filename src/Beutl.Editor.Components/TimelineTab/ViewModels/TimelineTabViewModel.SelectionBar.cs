using Avalonia.Threading;
using Beutl.Editor.Components.Narration;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

// The bar at the bottom of the timeline, with what can be done with several selected elements. A notice takes its place.
public sealed partial class TimelineTabViewModel
{
    private bool _isSelectionBarUpdateQueued;

    internal ReactivePropertySlim<bool> ShowsSelectionBar { get; } = new();

    internal ReactivePropertySlim<bool> CanGroupSelected { get; } = new();

    internal ReactivePropertySlim<bool> CanDuplicateSelected { get; } = new();

    internal ReactivePropertySlim<bool> CanMoveSelected { get; } = new();

    internal ReactivePropertySlim<bool> CanDeleteSelected { get; } = new();

    // Set by the view while the pointer drags something over the timeline, which the bar would be in the way of.
    internal ReactivePropertySlim<bool> IsPointerDragging { get; } = new();

    internal bool CanAlignSelection() => _selection.SelectedElements.Any(element => !Scene.IsElementLocked(element));

    internal void AlignSelection(ElementAlignment alignment)
        => EditorContext.GetRequiredService<IElementAlignmentService>()
            .Align(Scene, [.. _selection.SelectedElements], alignment, CurrentTime.Value);

    private void TrackSelectionBar()
    {
        void OnEdited(object? sender, EventArgs e)
        {
            // A move, or a layer's lock, changes what the selected elements allow. Their own locks tell of themselves.
            if (_selection.SelectedElements.Count > 1 && (sender is TimelineLayer || GroupLayout.IsAffectedBy(sender)))
                InvalidateSelectionBar();
        }

        Scene.Edited += OnEdited;
        Disposable.Create(() => Scene.Edited -= OnEdited).AddTo(_disposables);
        _selection.SelectedElements.CollectionChangedAsObservable()
            .Subscribe(_ => InvalidateSelectionBar())
            .AddTo(_disposables);
        IsPointerDragging.Skip(1).Subscribe(_ => InvalidateSelectionBar()).AddTo(_disposables);
        IsPointerDragging.AddTo(_disposables);
        ShowsSelectionBar.AddTo(_disposables);
        CanGroupSelected.AddTo(_disposables);
        CanDuplicateSelected.AddTo(_disposables);
        CanMoveSelected.AddTo(_disposables);
        CanDeleteSelected.AddTo(_disposables);
        UpdateSelectionBar();
    }

    internal void InvalidateSelectionBar()
    {
        if (_isSelectionBarUpdateQueued) return;

        _isSelectionBarUpdateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _isSelectionBarUpdateQueued = false;
            if (!_isDisposed) UpdateSelectionBar();
        }, DispatcherPriority.Render);
    }

    private void UpdateSelectionBar()
    {
        bool shows = _selection.SelectedElements.Count > 1 && !IsPointerDragging.Value && Notice.Value is null
                     && Narration?.State.Value is null or NarrationState.Off;
        if (shows)
        {
            CanGroupSelected.Value = CanGroupSelection();
            CanDuplicateSelected.Value = CanDuplicateSelectedElements();
            CanMoveSelected.Value = CanAlignSelection();
            // An element whose file recovery keeps does not move, but it can be deleted.
            CanDeleteSelected.Value = _selection.SelectedElements.Any(element => !Scene.IsElementLockedByUser(element));
        }

        ShowsSelectionBar.Value = shows;
    }
}
