using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Editor.Components.AutoSplitTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Reactive;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.AutoSplitTab.Views;

public sealed partial class AutoSplitTabView : UserControl
{
    private const double WideWidth = 800;
    private const double LeastPreviewHeight = 112;
    private readonly Func<PointerWheelEventArgs, bool> _usesGestureAxes;
    private readonly CompositeDisposable _subscriptions = [];
    private bool? _isWide;

    public AutoSplitTabView() : this(NativeScrollInput.UsesGestureAxes) { }

    internal AutoSplitTabView(Func<PointerWheelEventArgs, bool> usesGestureAxes)
    {
        _usesGestureAxes = usesGestureAxes;
        InitializeComponent();
        ThresholdField.Limit(-120f, 0f, 1f);
        MinimumField.Limit(20, 3_600_000, 20);
        PaddingField.Limit(0, 3_600_000, 10);
        PaddingField.ValueChanged += (_, _) =>
        {
            if (ViewModel is { } viewModel) viewModel.Silence.PaddingMilliseconds.Value = PaddingField.Value;
        };
        CutThresholdField.Limit(0.01f, 1f, 0.01f);
        CutMinimumField.Limit(20, 3_600_000, 20);
        ThresholdField.ShowsRange = MinimumField.ShowsRange = PaddingField.ShowsRange = false;
        CutThresholdField.ShowsRange = CutMinimumField.ShowsRange = false;

        NativeScrollInput.AttachWhileShown(this);
        // Cover the empty preview area and handle input before nested scroll controls consume it.
        PreviewPane.AddHandler(PointerWheelChangedEvent, OnPreviewWheelChanged, RoutingStrategies.Tunnel);
        PreviewPane.AddHandler(PointerTouchPadGestureMagnifyEvent, OnPreviewMagnify);
        MacOSEvents.AddSmartMagnifyHandler(PreviewPane, (_, e) =>
        {
            FindLarge()?.Analysis?.ResetPreview();
            e.Handled = true;
        });
        BodyScroll.SizeChanged += (_, _) => UpdateContentHeight();
        OptionsScroll.SizeChanged += (_, _) => UpdateContentHeight();
        ArrangePanes(isWide: false);
    }

    private AutoSplitTabViewModel? ViewModel => DataContext as AutoSplitTabViewModel;

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        ArrangePanes(e.NewSize.Width >= WideWidth);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Observe();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _subscriptions.Clear();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree()) Observe();
    }

    private void Observe()
    {
        _subscriptions.Clear();
        if (ViewModel is not { } viewModel) return;

        ThresholdField.Connect(viewModel.Silence.ThresholdDb).AddTo(_subscriptions);
        MinimumField.Connect(viewModel.Silence.MinimumMilliseconds).AddTo(_subscriptions);
        viewModel.Silence.PaddingMilliseconds.GetObservable().Subscribe(value => PaddingField.Value = value).AddTo(_subscriptions);
        CutThresholdField.Connect(viewModel.Cuts.Threshold).AddTo(_subscriptions);
        CutMinimumField.Connect(viewModel.Cuts.MinimumMilliseconds).AddTo(_subscriptions);
        viewModel.Kind.Subscribe(kind => Kinds.SelectedIndex = (int)kind).AddTo(_subscriptions);
        viewModel.Current.Subscribe(Show).AddTo(_subscriptions);
    }

    private void Show(AutoSplitBatch? batch)
    {
        bool hasSeveral = batch?.HasSeveral == true;
        Alone.IsVisible = !hasSeveral;
        RowsScroll.IsVisible = hasSeveral;
        Alone.DataContext = hasSeveral ? null : batch?.Items[0];
        Rows.ItemsSource = hasSeveral ? batch!.Items : null;
    }

    // Beside the preview where there is room for it, and below it otherwise.
    private void ArrangePanes(bool isWide)
    {
        if (_isWide == isWide) return;
        _isWide = isWide;
        ContentLayout.ColumnDefinitions = new(isWide ? "*,360" : "*");
        ContentLayout.RowDefinitions = new(isWide ? "*" : "*,Auto");
        Grid.SetColumn(OptionsScroll, isWide ? 1 : 0);
        Grid.SetRow(OptionsScroll, isWide ? 0 : 1);
        PreviewPane.Margin = isWide ? new Thickness(8, 8, 0, 8) : new Thickness(8, 8, 8, 0);
        BodyScroll.VerticalScrollBarVisibility = isWide ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        OptionsScroll.VerticalScrollBarVisibility = isWide ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        UpdateContentHeight();
    }

    private void UpdateContentHeight()
    {
        ContentLayout.Height = _isWide == true
            ? double.NaN
            : Math.Max(BodyScroll.Bounds.Height, LeastPreviewHeight + PreviewPane.Margin.Top + OptionsScroll.Bounds.Height);
    }

    internal void Toggle(AutoSplitItemViewModel item)
    {
        if (ViewModel?.Current.Value is not { } batch) return;
        batch.Toggle(item);
        if (!item.IsOpen.Value) return;
        // All of it, from its name on.
        Dispatcher.UIThread.Post(() =>
        {
            if (Rows.ContainerFromItem(item) is { } row) RowsScroll.Offset = RowsScroll.Offset.WithY(row.Bounds.Y);
        }, DispatcherPriority.Loaded);
    }

    // The one that can be zoomed.
    private AutoSplitPreview? FindLarge()
        => Alone.IsVisible ? Alone
            : Rows.GetVisualDescendants().OfType<AutoSplitPreview>().FirstOrDefault(static preview => preview.IsLarge);

    private void OnKindChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ViewModel is { } viewModel && Kinds.SelectedIndex >= 0) viewModel.SwitchTo((AutoSplitKind)Kinds.SelectedIndex);
    }

    private void OnRefreshClick(object? sender, RoutedEventArgs e) => ViewModel?.Refresh();

    private async void OnApplyClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel) await viewModel.ApplyAsync();
    }

    private void OnPreviewWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (ViewModel is not { } viewModel) return;
        AutoSplitPreview? large = FindLarge();
        IAutoSplitAnalysis? analysis = large?.Analysis;
        double width = large?.PlotControl.Bounds.Width ?? 0;
        bool zooms = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
        // The rows scroll, unless the pointer is on one that is zoomed in.
        if (!zooms && RowsScroll.IsVisible
            && (analysis?.CanZoomOut != true || !new Rect(large!.Bounds.Size).Contains(e.GetPosition(large))))
        {
            return;
        }

        if (zooms)
        {
            if (width > 0) analysis?.ZoomPreview(Math.Pow(1.2, e.Delta.Y), e.GetPosition(large!.PlotControl).X / width);
        }
        else
        {
            Vector delta = TimelineHelper.GetScrollOffsetDelta(e, _usesGestureAxes(e), viewModel.GetRequiredService<GlobalConfiguration>().EditorConfig);
            if (width > 0) analysis?.ScrollPreview(delta.X * analysis.PreviewRange.Duration.ToSeconds() / width);
            ScrollViewer scroll = RowsScroll.IsVisible && RowsScroll.Extent.Height > RowsScroll.Viewport.Height ? RowsScroll : BodyScroll;
            scroll.Offset = scroll.Offset.WithY(scroll.Offset.Y + delta.Y);
        }

        e.Handled = true;
    }

    private void OnPreviewMagnify(object? sender, PointerDeltaEventArgs e)
    {
        if (FindLarge() is { Analysis: { } analysis, PlotControl: { Bounds.Width: > 0 } plot }
            && NativeScrollInput.TryGetMagnifyFactor(e, out double factor))
        {
            analysis.ZoomPreview(factor, e.GetPosition(plot).X / plot.Bounds.Width);
        }

        e.Handled = true;
    }
}
