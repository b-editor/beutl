using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Beutl.Editor.Components.TimelineTab.Views;

public abstract partial class TimelineMediaControl : Control
{
    private ScrollViewer? _scrollViewer;
    private int _lastNotifiedStart = -1;
    private int _lastNotifiedEnd = -1;

    public event Action<int, int>? VisibleRangeChanged;

    static TimelineMediaControl()
    {
        AffectsRender<TimelineMediaControl>(
            ContentWidthProperty,
            ContentOffsetXProperty,
            IsPreviewActiveProperty);
    }

    [GeneratedStyledProperty(DefaultValue = double.NaN)]
    public partial double ContentWidth { get; set; }

    [GeneratedStyledProperty]
    public partial double ContentOffsetX { get; set; }

    [GeneratedStyledProperty]
    public partial bool IsPreviewActive { get; set; }

    protected bool HasCustomLayout => IsPreviewActive || !double.IsNaN(ContentWidth) || ContentOffsetX != 0;

    protected ScrollViewer? ScrollHost => _scrollViewer;

    protected void ResetLastNotifiedRange()
    {
        _lastNotifiedStart = -1;
        _lastNotifiedEnd = -1;
    }

    protected abstract (int Start, int End) ComputeVisibleRangeCore();

    protected abstract void ClearMediaOnDetach();

    protected void NotifyVisibleRangeIfChanged()
    {
        var (start, end) = ComputeVisibleRangeCore();
        if (start != _lastNotifiedStart || end != _lastNotifiedEnd)
        {
            _lastNotifiedStart = start;
            _lastNotifiedEnd = end;
            VisibleRangeChanged?.Invoke(start, end);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ContentOffsetXProperty
            || change.Property == ContentWidthProperty
            || change.Property == BoundsProperty
            || (change.Property == IsVisibleProperty && IsVisible))
        {
            NotifyVisibleRangeIfChanged();
        }
        else if (change.Property == IsPreviewActiveProperty)
        {
            OnIsPreviewActiveChanged();
        }
    }

    protected virtual void OnIsPreviewActiveChanged() => NotifyVisibleRangeIfChanged();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _scrollViewer = this.FindAncestorOfType<ScrollViewer>();
        _scrollViewer?.PropertyChanged += OnScrollViewerPropertyChanged;
        if (IsVisible)
            NotifyVisibleRangeIfChanged();
    }

    private void OnScrollViewerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (!IsVisible)
            return;

        if (e.Property == ScrollViewer.OffsetProperty ||
            e.Property == ScrollViewer.ViewportProperty)
        {
            InvalidateVisual();
            NotifyVisibleRangeIfChanged();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ClearMediaOnDetach();
        _scrollViewer?.PropertyChanged -= OnScrollViewerPropertyChanged;
        _scrollViewer = null;
    }
}
