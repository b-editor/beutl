using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class ElementView
{
    private IDisposable? _scrollSubscription;

    private void InitializeName()
    {
        border.GetObservable(MarginProperty).Subscribe(_ => KeepNameInView());
        ActualThemeVariantChanged += (_, _) => UpdateWaveformBrush();
        this.GetObservable(DataContextProperty)
            .Select(context => context is ElementViewModel viewModel ? viewModel.Color : Observable.Empty<Avalonia.Media.Color>())
            .Switch()
            .Subscribe(_ => UpdateWaveformBrush());
    }

    private void UpdateWaveformBrush()
    {
        if (DataContext is not ElementViewModel viewModel) return;

        waveformControl.WaveformBrush = new ImmutableSolidColorBrush(
            ColorGenerator.GetWaveformColor(viewModel.Color.Value, ActualThemeVariant == ThemeVariant.Light));
    }

    // The scroll viewer moves the elements in the layout pass after its offset changes, in which the name moves back.
    private void FollowScrolling(ScrollViewer? scroll)
    {
        _scrollSubscription?.Dispose();
        _scrollSubscription = scroll?.GetObservable(ScrollViewer.OffsetProperty).Subscribe(_ => KeepNameInView());
    }

    // Both sides are rounded as the layout rounds them, so that the name stays on one pixel while scrolling.
    private void KeepNameInView()
    {
        if (_timeline is null) return;

        double scale = LayoutHelper.GetLayoutScale(this);
        double left = LayoutHelper.RoundLayoutValue(border.Margin.Left, scale) + border.BorderThickness.Left;
        nameHost.ViewLeft = Math.Max(0, LayoutHelper.RoundLayoutValue(_timeline.ContentScroll.Offset.X, scale) - left);
    }

    // A name that its tag cuts off shows as a whole while the pointer is on it.
    private void UpdateHoveredName(PointerEventArgs e)
        => nameHost.ShowsWholeName = nameHost.TagBounds.Contains(e.GetPosition(nameHost));

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        nameHost.ShowsWholeName = false;
    }
}
