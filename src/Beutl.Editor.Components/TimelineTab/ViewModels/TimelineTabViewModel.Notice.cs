using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class TimelineTabViewModel
{
    // The step of the history that the notice is about.
    private long? _noticedTransaction;

    // Whether that step is being done over, which leaves the notice there.
    private bool _isRedoingNoticed;

    internal ReactivePropertySlim<TimelineNotice?> Notice { get; } = new();

    // The last one, which is still in sight while its card goes away.
    internal ReactivePropertySlim<TimelineNotice?> LastNotice { get; } = new();

    internal void ShowNotice(TimelineNotice? notice)
    {
        if (_isDisposed) return;

        _noticedTransaction = CurrentTransaction;
        if (notice is not null) LastNotice.Value = notice;
        Notice.Value = notice;
    }

    private HistoryManager History => EditorContext.GetRequiredService<HistoryManager>();

    private long? CurrentTransaction => History.Entries[History.CurrentIndex].TransactionId;

    // What came of something is told until the next edit or selection.
    private void TrackNotice()
    {
        Notice.AddTo(_disposables);
        LastNotice.AddTo(_disposables);
        Notice.Skip(1).Subscribe(_ => InvalidateSelectionBar()).AddTo(_disposables);
        _selection.SelectedElements.CollectionChangedAsObservable().Subscribe(_ => EndNotice()).AddTo(_disposables);
        EditorContext.GetService<HistoryManager>()?.StateChanged
            .Where(_ => CurrentTransaction != _noticedTransaction)
            .Subscribe(_ => EndNotice())
            .AddTo(_disposables);
    }

    private void EndNotice()
    {
        if (!_isRedoingNoticed && Notice.Value is { CanClose: true }) ShowNotice(null);
    }
}
