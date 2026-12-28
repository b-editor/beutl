using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using FluentAvalonia.UI.Controls.Primitives;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Holds the loop window at its field. It stays open while the preview plays and other things are pressed, so that the
// result can be watched, until its close button or Escape.
internal sealed class LoopFlyout : FAPickerFlyoutBase
{
    private readonly LoopViewModel _viewModel;

    public LoopFlyout(LoopViewModel viewModel)
    {
        _viewModel = viewModel;
        Placement = PlacementMode.BottomEdgeAlignedRight;
        viewModel.Ended += (_, _) => Hide();
        Closed += (_, _) => viewModel.Dispose();
    }

    protected override Control CreatePresenter()
    {
        var presenter = new DraggablePickerFlyoutPresenter
        {
            Title = _viewModel.Title,
            Width = 360,
            Content = new LoopView { DataContext = _viewModel },
        };
        presenter.CloseClicked += (_, _) => Hide();
        presenter.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Hide();
        };
        return presenter;
    }

    protected override void OnOpening(CancelEventArgs args)
    {
        base.OnOpening(args);
        Popup.IsLightDismissEnabled = false;
    }

    protected override void OnConfirmed()
    {
    }

    protected override bool ShouldShowConfirmationButtons() => false;
}
