using Beutl.Media;
using Reactive.Bindings;

namespace Beutl.Editor.Components.AnalysisTab;

// The status and preview navigation the tab and its view need from either analysis. Their own
// settings and preview data stay on the concrete types for the XAML and the settings hooks.
public interface IAnalysisPreview : IDisposable
{
    IReactiveProperty<bool> IsBusy { get; }
    IReactiveProperty<int> Progress { get; }
    IReactiveProperty<bool> IsProgressIndeterminate { get; }
    IReactiveProperty<string> Status { get; }
    TimeRange ClipRange { get; }
    bool CanZoomIn { get; }
    bool CanZoomOut { get; }
    TimeRange PreviewRange { get; }
    CancellationToken LifetimeToken { get; }
    event EventHandler? PreviewChanged;

    Task AnalyzeAsync();
    Task<bool> ApplyAsync();
    void ZoomPreview(bool zoomIn);
    void ZoomPreview(double factor, double anchor);
    void ScrollPreview(double seconds);
    void PanPreview(double seconds);
    void ResetPreview();
}
