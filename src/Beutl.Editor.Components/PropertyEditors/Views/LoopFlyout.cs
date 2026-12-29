using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Input;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using FluentAvalonia.UI.Controls.Primitives;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Holds the loop window at its field. It stays open while the preview plays and other things are pressed, so that the
// result can be watched, until its close button or Escape.
internal sealed class LoopFlyout : FAPickerFlyoutBase
{
    private static readonly ConditionalWeakTable<PropertyEditorViewModel, LoopFlyout> s_last = [];
    private readonly LoopViewModel _viewModel;

    private LoopFlyout(LoopViewModel viewModel)
    {
        _viewModel = viewModel;
        Placement = PlacementMode.BottomEdgeAlignedRight;
        viewModel.Ended += (_, _) => Hide();
        Closed += (_, _) => viewModel.Dispose();
    }

    // The window for the loop of editor's value, or null while it is open already, as there are two ways to it, or while there
    // is nothing to repeat.
    public static LoopFlyout? Create(PropertyEditorViewModel editor)
    {
        if (editor.IsDisposed || !LoopViewModel.CanLoop(editor)
            || (s_last.TryGetValue(editor, out LoopFlyout? last) && last.IsOpen))
        {
            return null;
        }

        var window = new LoopFlyout(new LoopViewModel(editor));
        s_last.AddOrUpdate(editor, window);
        return window;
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
