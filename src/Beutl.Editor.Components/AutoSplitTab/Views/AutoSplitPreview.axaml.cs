using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components.AutoSplitTab.ViewModels;
using Beutl.Media;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.AutoSplitTab.Views;

// The waveform or the differences between the frames of one element, with what was found in it.
public sealed partial class AutoSplitPreview : UserControl
{
    private const double RowNameHeight = 21;
    private const double OpenNameHeight = 24;
    private const double RowPlotHeight = 24;
    private const double OpenPlotHeight = 80;
    private readonly CompositeDisposable _subscriptions = [];
    private AutoSplitItemViewModel? _item;
    private bool _updatingScroll;

    public AutoSplitPreview()
    {
        InitializeComponent();
        Plot.SizeChanged += (_, _) => UpdatePlayhead();
    }

    // Whether it is the only element, which fills the room there is and has its name in the bar of the tab.
    [GeneratedStyledProperty]
    public partial bool IsAlone { get; set; }

    internal IAutoSplitAnalysis? Analysis => _item?.Analysis;

    internal Control PlotControl => _item?.Kind == AutoSplitKind.Cuts ? Differences : Waveform;

    // Whether it can be zoomed, as one that is only a row cannot.
    internal bool IsLarge => _item is { } item && (IsAlone || item.IsOpen.Value);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Observe(DataContext as AutoSplitItemViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Observe(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree()) Observe(DataContext as AutoSplitItemViewModel);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsAloneProperty) UpdateLayoutOfParts();
    }

    private void Observe(AutoSplitItemViewModel? item)
    {
        if (_item != null) _item.Analysis.PreviewChanged -= OnPreviewChanged;
        _subscriptions.Clear();
        _item = item;
        if (item != null)
        {
            item.Analysis.PreviewChanged += OnPreviewChanged;
            item.CurrentTime?.Subscribe(_ => UpdatePlayhead()).AddTo(_subscriptions);
            item.IsOpen.Subscribe(_ => UpdateLayoutOfParts()).AddTo(_subscriptions);
            item.IsReading.Subscribe(_ => UpdateLayoutOfParts()).AddTo(_subscriptions);
            item.Analysis.Progress.Subscribe(value => RowProgress.Value = value).AddTo(_subscriptions);
        }

        UpdateLayoutOfParts();
        UpdatePreview();
    }

    private void OnPreviewChanged(object? sender, EventArgs e) => UpdatePreview();

    private void UpdateLayoutOfParts()
    {
        bool isLarge = IsLarge;
        bool isCuts = _item?.Kind == AutoSplitKind.Cuts;
        bool isReading = _item?.IsReading.Value == true;
        ToggleButton.IsVisible = !IsAlone;
        ToggleButton.Classes.Set("open", isLarge);
        // The whole row can be clicked, and only its name once it is open.
        Grid.SetRowSpan(ToggleButton, isLarge ? 1 : 2);
        Parts.RowDefinitions[0].Height = new GridLength(IsAlone ? 0 : isLarge ? OpenNameHeight : RowNameHeight);
        Block.IsVisible = isLarge;
        Plot.IsHitTestVisible = isLarge;
        Plot.Margin = isLarge ? new Thickness(8) : new Thickness(8, 0, 8, 3);
        Plot.Height = IsAlone ? double.NaN : isLarge ? OpenPlotHeight : RowPlotHeight;
        Waveform.IsVisible = !isCuts;
        Differences.IsVisible = isCuts;
        RowProgress.IsVisible = isReading && !IsAlone;
        Times.IsVisible = isLarge;
        UpdateScroll();
        UpdatePlayhead();
    }

    private void UpdatePreview()
    {
        TimeRange window = Analysis?.PreviewRange ?? default;
        switch (Analysis)
        {
            case SilenceSplitViewModel silence:
                double duration = window.Duration.ToSeconds();
                MediaTime start = silence.ClipRange.Start + window.Start;
                MediaTime end = start + window.Duration;
                Waveform.SetChunks(silence.PreviewChunks);
                Waveform.SetHighlights([.. silence.Ranges.Where(range => range.End > start && range.Start < end).Select(range => (
                    (range.Start - start).ToSeconds() / duration, (range.End - start).ToSeconds() / duration))]);
                break;
            case CutDetectionViewModel cuts:
                Differences.SetData(cuts.Frames, cuts.ClipRange, window, cuts.Candidates, cuts.Threshold);
                break;
            default:
                Waveform.SetChunks([]);
                Waveform.SetHighlights([]);
                Differences.SetData([], default, default, [], 0);
                break;
        }

        PreviewStartTime.Text = FormatTime(window.Start.ToSeconds());
        PreviewEndTime.Text = FormatTime(window.End.ToSeconds());
        ZoomInButton.IsEnabled = Analysis?.CanZoomIn == true;
        ZoomOutButton.IsEnabled = ResetZoomButton.IsEnabled = Analysis?.CanZoomOut == true;
        UpdateScroll();
        UpdatePlayhead();
    }

    // There is nothing to scroll while all of the element is in sight.
    private void UpdateScroll()
    {
        PreviewScroll.IsVisible = IsLarge && Analysis?.CanZoomOut == true;
        TimeRange window = Analysis?.PreviewRange ?? default;
        double duration = window.Duration.ToSeconds();
        _updatingScroll = true;
        try
        {
            PreviewScroll.Maximum = Math.Max(0, (Analysis?.ClipRange.Duration.ToSeconds() ?? 0) - duration);
            PreviewScroll.ViewportSize = duration;
            PreviewScroll.SmallChange = Math.Max(0.02, duration / 10);
            PreviewScroll.LargeChange = duration;
            PreviewScroll.Value = window.Start.ToSeconds();
        }
        finally
        {
            _updatingScroll = false;
        }
    }

    private void UpdatePlayhead()
    {
        TimeRange window = Analysis?.PreviewRange ?? default;
        double position = _item is { CurrentTime.Value: var time, IsReading.Value: false } item && window.Duration > MediaTime.Zero
            ? (time - item.Analysis.ClipRange.Start - window.Start).ToSeconds() / window.Duration.ToSeconds()
            : double.NaN;
        Playhead.IsVisible = position is >= 0 and <= 1;
        if (!Playhead.IsVisible) return;
        double width = Plot.Bounds.Width;
        Playhead.Height = Plot.Bounds.Height;
        Canvas.SetLeft(Playhead, Math.Clamp(position * width, 0, Math.Max(0, width - Playhead.Width)));
    }

    private static string FormatTime(double seconds)
    {
        long centiseconds = (long)Math.Round(seconds * 100);
        return $"{centiseconds / 360000:00}:{centiseconds / 6000 % 60:00}:{centiseconds / 100 % 60:00}.{centiseconds % 100:00}";
    }

    private void OnToggleClick(object? sender, RoutedEventArgs e)
    {
        if (_item is { } item && this.FindAncestorOfType<AutoSplitTabView>() is { } tab) tab.Toggle(item);
    }

    private void OnPreviewScrollChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_updatingScroll) Analysis?.PanPreview(e.NewValue);
    }

    private void OnZoomInClick(object? sender, RoutedEventArgs e) => Analysis?.ZoomPreview(true);

    private void OnZoomOutClick(object? sender, RoutedEventArgs e) => Analysis?.ZoomPreview(false);

    private void OnResetZoomClick(object? sender, RoutedEventArgs e) => Analysis?.ResetPreview();
}
