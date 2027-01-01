using Beutl.Media;
using Reactive.Bindings;

namespace Beutl.Editor.Components.AutoSplitTab.ViewModels;

// What looks for silences or for cuts in one element, as far as the tab needs to know it.
public interface IAutoSplitAnalysis : IDisposable
{
    IReactiveProperty<bool> IsBusy { get; }
    IReactiveProperty<int> Progress { get; }
    IReactiveProperty<bool> IsProgressIndeterminate { get; }
    IReactiveProperty<string> Status { get; }
    IReactiveProperty<bool> CanApply { get; }
    TimeRange ClipRange { get; }
    bool HasLinkedElements { get; }
    // Whether it has read the element, could not read it, or has to read it again as the scene has changed since.
    bool HasResult { get; }
    bool HasFailed { get; }
    bool IsStale { get; }
    // How many silences or cuts there are, and how long they are together.
    int FoundCount { get; }
    double FoundSeconds { get; }
    bool CanZoomIn { get; }
    bool CanZoomOut { get; }
    TimeRange PreviewRange { get; }
    CancellationToken LifetimeToken { get; }
    event EventHandler? PreviewChanged;

    Task AnalyzeAsync();
    // Splits at what was found in all of batch, this one among them, in one step of the history. This one says how far it is.
    Task<bool> ApplyAsync(IReadOnlyList<IAutoSplitAnalysis> batch);
    void ZoomPreview(bool zoomIn);
    void ZoomPreview(double factor, double anchor);
    void ScrollPreview(double seconds);
    void PanPreview(double seconds);
    void ResetPreview();
}
