using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Models;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.TimelineTab.Views;

// The frames that are kept have a line along the lower edge of the ruler. Its tip says what they are, and the menu of the ruler
// deletes them.
public sealed partial class TimelineTabView
{
    // How near the lower edge the pointer is on the line.
    private const double CachedFramesReach = 8;

    private bool IsRulerMenuOpen => Scale.ContextFlyout is FAMenuFlyout { IsOpen: true };

    private void SubscribeCachedFrames(TimelineTabViewModel viewModel)
    {
        viewModel.TargetedCache.Subscribe(Scale.SetTargetedCache).DisposeWith(_disposables);
        Disposable.Create(() =>
        {
            viewModel.TargetedCache.Value = null;
            TellRuler(viewModel);
        }).DisposeWith(_disposables);
    }

    // x is null while the pointer is not on the line.
    private void HoverCachedFrames(TimelineTabViewModel viewModel, double? x)
    {
        // What the menu acts on stays until it closes.
        if (IsRulerMenuOpen) return;

        viewModel.TargetedCache.Value = x?.PixelToTime(viewModel.Options.Value.Scale) is { } time ? viewModel.FindCacheBlock(time) : null;
        TellRuler(viewModel);
    }

    // Until the pointer moves again, as the frames may have gone.
    private void ReleaseCachedFrames()
    {
        if (ViewModel is not { } viewModel) return;

        viewModel.TargetedCache.Value = null;
        TellRuler(viewModel);
    }

    // Below the ruler, as the menu would lie over the line of what it acts on.
    private void ShowRulerMenu(ContextRequestedEventArgs e)
    {
        if (ViewModel is not { } viewModel || Scale.ContextFlyout is not FAMenuFlyout menu) return;

        // The keyboard asks for it at the present time.
        double x = e.TryGetPosition(Scale, out Point position) ? position.X : viewModel.SeekBarMargin.Value.Left - Scale.Offset.X;
        CacheBlock? target = viewModel.FindCachedFrames((x + Scale.Offset.X).PixelToTime(viewModel.Options.Value.Scale));
        bool hasFrames = viewModel.BufferStatus.CacheBlocks.Value.Length > 0;
        DeselectRangeItem.IsVisible = viewModel.FrameSelection.Value is not null;
        DeleteCachedFramesItem.IsVisible = target is not null;
        DeleteAllCachedFramesItem.IsVisible = CachedFramesSeparator.IsVisible = hasFrames;

        ToolTip.SetIsOpen(Scale, false);
        viewModel.TargetedCache.Value = target;
        menu.Placement = PlacementMode.BottomEdgeAlignedLeft;
        menu.HorizontalOffset = Math.Clamp(x, 0, Scale.Bounds.Width);
        menu.ShowAt(Scale);
        e.Handled = true;
    }
}
