using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Editor.Components.AnalysisTab;
using Beutl.Editor.Components.AnalysisTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;

namespace Beutl.Editor.Components.SilenceSplitTab.Views;

public partial class SilenceSplitTabView : AnalysisTabView
{
    public SilenceSplitTabView()
        : this(NativeScrollInput.UsesGestureAxes) { }

    internal SilenceSplitTabView(Func<PointerWheelEventArgs, bool> usesGestureAxes)
        : base(usesGestureAxes)
    {
        InitializeComponent();
        InitializeCommon();
    }

    protected override Control PreviewControl => Waveform;

    protected override void UpdatePreview(IAnalysisPreview? analysis)
    {
        if (analysis is not SilenceSplitViewModel model)
        {
            Waveform.SetChunks([]);
            Waveform.SetHighlights([]);
            return;
        }

        var window = model.PreviewRange;
        double duration = window.Duration.ToSeconds();
        var start = model.ClipRange.Start + window.Start;
        var end = start + window.Duration;
        Waveform.SetChunks(model.PreviewChunks);
        Waveform.SetHighlights(
            model
                .Ranges.Where(r => r.End > start && r.Start < end)
                .Select(r => ((r.Start - start).ToSeconds() / duration, (r.End - start).ToSeconds() / duration))
                .ToArray()
        );
    }

    private void OnPreviewScrollChanged(object? sender, RangeBaseValueChangedEventArgs e) =>
        OnPreviewScrollChangedCore(e);

    private void OnZoomInClick(object? sender, RoutedEventArgs e) => ZoomIn();

    private void OnZoomOutClick(object? sender, RoutedEventArgs e) => ZoomOut();

    private void OnResetZoomClick(object? sender, RoutedEventArgs e) => ResetZoom();

    private void OnRefreshClick(object? sender, RoutedEventArgs e) => RefreshAnalysis();

    private async void OnApplyClick(object? sender, RoutedEventArgs e) => await ApplyChangesAsync();
}
