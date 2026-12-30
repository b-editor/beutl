using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Configuration;
using Beutl.Editor.Components.AnalysisTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Media;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.AnalysisTab.Views;

// The view logic shared by the cut detection and the silence split tabs. Derived views keep their
// own XAML and supply the preview control and its drawing; input, layout, playhead and zoom are here.
public abstract class AnalysisTabView : UserControl
{
    private readonly Func<PointerWheelEventArgs, bool> _usesGestureAxes;
    private IDisposable? _subscription;
    private IDisposable? _clockSubscription;
    private IAnalysisPreview? _analysis;
    private bool _attached;
    private bool _wide;
    private bool _updatingPreview;
    private Grid? _previewPane;
    private Grid? _contentLayout;
    private Grid? _footerLayout;
    private ScrollViewer? _bodyScroll;
    private ScrollViewer? _optionsScroll;
    private ScrollBar? _previewScroll;
    private TextBlock? _previewStartTime;
    private TextBlock? _previewEndTime;
    private TextBlock? _zoomLevel;
    private Button? _zoomInButton;
    private Button? _zoomOutButton;
    private Button? _resetZoomButton;
    private Button? _applyButton;
    private Border? _playhead;
    private Border? _parameterGroup;
    private StackPanel? _optionsStack;
    private StackPanel? _modeStack;

    protected AnalysisTabView(Func<PointerWheelEventArgs, bool> usesGestureAxes)
    {
        _usesGestureAxes = usesGestureAxes;
    }

    protected abstract Control PreviewControl { get; }

    protected abstract void UpdatePreview(IAnalysisPreview? analysis);

    // Called by a derived constructor after its InitializeComponent has loaded its XAML.
    protected void InitializeCommon()
    {
        NativeScrollInput.AttachWhileShown(this);
        _previewPane = this.FindControl<Grid>("PreviewPane");
        _contentLayout = this.FindControl<Grid>("ContentLayout");
        _footerLayout = this.FindControl<Grid>("FooterLayout");
        _bodyScroll = this.FindControl<ScrollViewer>("BodyScroll");
        _optionsScroll = this.FindControl<ScrollViewer>("OptionsScroll");
        _previewScroll = this.FindControl<ScrollBar>("PreviewScroll");
        _previewStartTime = this.FindControl<TextBlock>("PreviewStartTime");
        _previewEndTime = this.FindControl<TextBlock>("PreviewEndTime");
        _zoomLevel = this.FindControl<TextBlock>("ZoomLevel");
        _zoomInButton = this.FindControl<Button>("ZoomInButton");
        _zoomOutButton = this.FindControl<Button>("ZoomOutButton");
        _resetZoomButton = this.FindControl<Button>("ResetZoomButton");
        _applyButton = this.FindControl<Button>("ApplyButton");
        _playhead = this.FindControl<Border>("Playhead");
        _parameterGroup = this.FindControl<Border>("ParameterGroup");
        _optionsStack = this.FindControl<StackPanel>("OptionsStack");
        _modeStack = this.FindControl<StackPanel>("ModeStack");
        // Cover the empty preview area and handle input before nested scroll controls consume it.
        _previewPane!.AddHandler(PointerWheelChangedEvent, OnPreviewWheelChanged, RoutingStrategies.Tunnel);
        _previewPane.AddHandler(PointerTouchPadGestureMagnifyEvent, OnPreviewMagnify);
        MacOSEvents.AddSmartMagnifyHandler(_previewPane, (_, e) =>
        {
            ResetZoom();
            e.Handled = true;
        });
        PreviewControl.SizeChanged += (_, _) => UpdatePlayhead();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        bool wide = e.NewSize.Width >= 800;
        if (_wide == wide) return;
        _wide = wide;
        _contentLayout!.ColumnDefinitions = new(wide ? "*,360" : "*");
        _contentLayout.RowDefinitions = new(wide ? "*" : "Auto,Auto");
        Grid.SetColumn(_optionsScroll!, wide ? 1 : 0);
        Grid.SetRow(_optionsScroll!, wide ? 0 : 1);
        _bodyScroll!.VerticalScrollBarVisibility = wide ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        _optionsScroll!.VerticalScrollBarVisibility = wide ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        PreviewControl.Height = wide ? double.NaN : 112;
        PreviewControl.MinHeight = wide ? 0 : 64;
        _previewPane!.RowSpacing = wide ? 4 : 8;
        _parameterGroup!.Padding = new(wide ? 8 : 12);
        _optionsStack!.Spacing = wide ? 8 : 12;
        _modeStack!.Spacing = wide ? 4 : 8;
        _footerLayout!.ColumnDefinitions = new(wide ? "*,Auto" : "*");
        _footerLayout.RowDefinitions = new(wide ? "Auto" : "Auto,Auto");
        Grid.SetColumn(_applyButton!, wide ? 1 : 0);
        Grid.SetRow(_applyButton!, wide ? 0 : 1);
        _applyButton!.MinWidth = wide ? 128 : 0;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        ObserveAnalysis();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _subscription?.Dispose();
        _subscription = null;
        _clockSubscription?.Dispose();
        _clockSubscription = null;
        SetAnalysis(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_attached) ObserveAnalysis();
    }

    private void ObserveAnalysis()
    {
        _subscription?.Dispose();
        _clockSubscription?.Dispose();
        SetAnalysis(null);
        if (DataContext is AnalysisTabViewModel vm)
        {
            _subscription = vm.AnalysisPreview.Subscribe(SetAnalysis);
            _clockSubscription = vm.CurrentTime?.Subscribe(_ => UpdatePlayhead());
        }
    }

    private void SetAnalysis(IAnalysisPreview? analysis)
    {
        if (_analysis != null) _analysis.PreviewChanged -= OnPreviewChanged;
        _analysis = analysis;
        if (_analysis != null) _analysis.PreviewChanged += OnPreviewChanged;
        OnPreviewChanged(this, EventArgs.Empty);
    }

    private void OnPreviewChanged(object? sender, EventArgs e)
    {
        UpdatePreview(_analysis);
        var window = _analysis?.PreviewRange ?? default;
        double duration = window.Duration.ToSeconds();
        _previewStartTime!.Text = FormatTime(window.Start.ToSeconds());
        _previewEndTime!.Text = FormatTime(window.End.ToSeconds());
        _zoomInButton!.IsEnabled = _analysis?.CanZoomIn == true;
        _zoomOutButton!.IsEnabled = _resetZoomButton!.IsEnabled = _previewScroll!.IsEnabled = _analysis?.CanZoomOut == true;
        double total = _analysis?.ClipRange.Duration.ToSeconds() ?? 0;
        _zoomLevel!.Text = $"{(duration > 0 ? total / duration : 1):0.#}×";
        _updatingPreview = true;
        try
        {
            _previewScroll.Maximum = Math.Max(0, total - duration);
            _previewScroll.ViewportSize = duration;
            _previewScroll.SmallChange = Math.Max(0.02, duration / 10);
            _previewScroll.LargeChange = duration;
            _previewScroll.Value = window.Start.ToSeconds();
        }
        finally
        {
            _updatingPreview = false;
        }
        UpdatePlayhead();
    }

    private void UpdatePlayhead()
    {
        MediaTime? time = (DataContext as AnalysisTabViewModel)?.CurrentTime?.Value;
        var window = _analysis?.PreviewRange ?? default;
        double position = time is { } current && _analysis != null && window.Duration > MediaTime.Zero
            ? (current - _analysis.ClipRange.Start - window.Start).ToSeconds() / window.Duration.ToSeconds()
            : double.NaN;
        _playhead!.IsVisible = position is >= 0 and <= 1;
        if (!_playhead.IsVisible) return;
        double width = PreviewControl.Bounds.Width;
        _playhead.Height = PreviewControl.Bounds.Height;
        Canvas.SetLeft(_playhead, Math.Clamp(position * width, 0, Math.Max(0, width - _playhead.Width)));
    }

    private static string FormatTime(double seconds)
    {
        long centiseconds = (long)Math.Round(seconds * 100);
        return $"{centiseconds / 360000:00}:{centiseconds / 6000 % 60:00}:{centiseconds / 100 % 60:00}.{centiseconds % 100:00}";
    }

    // The XAML of the derived views names these handlers.
    protected void OnPreviewScrollChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_updatingPreview) _analysis?.PanPreview(e.NewValue);
    }

    protected void OnZoomInClick(object? sender, RoutedEventArgs e) => _analysis?.ZoomPreview(true);
    protected void OnZoomOutClick(object? sender, RoutedEventArgs e) => _analysis?.ZoomPreview(false);
    protected void OnResetZoomClick(object? sender, RoutedEventArgs e) => ResetZoom();

    private void ResetZoom() => _analysis?.ResetPreview();
    protected void OnRefreshClick(object? sender, RoutedEventArgs e) => (DataContext as AnalysisTabViewModel)?.Refresh();

    protected async void OnApplyClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AnalysisTabViewModel model) await model.ApplyAsync();
    }

    private void OnPreviewWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        double width = PreviewControl.Bounds.Width;
        if (_analysis == null || width <= 0 || DataContext is not AnalysisTabViewModel vm) return;
        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
        {
            double anchor = e.GetPosition(PreviewControl).X / width;
            _analysis.ZoomPreview(Math.Pow(1.2, e.Delta.Y), anchor);
        }
        else
        {
            Vector delta = TimelineHelper.GetScrollOffsetDelta(e, _usesGestureAxes(e), vm.GetRequiredService<GlobalConfiguration>().EditorConfig);
            var range = _analysis.PreviewRange;
            _analysis.ScrollPreview(delta.X * range.Duration.ToSeconds() / width);
            _bodyScroll!.Offset = _bodyScroll.Offset.WithY(_bodyScroll.Offset.Y + delta.Y);
        }
        e.Handled = true;
    }

    private void OnPreviewMagnify(object? sender, PointerDeltaEventArgs e)
    {
        double width = PreviewControl.Bounds.Width;
        if (_analysis == null || width <= 0) return;
        if (NativeScrollInput.TryGetMagnifyFactor(e, out double factor))
            _analysis.ZoomPreview(factor, e.GetPosition(PreviewControl).X / width);
        e.Handled = true;
    }
}
