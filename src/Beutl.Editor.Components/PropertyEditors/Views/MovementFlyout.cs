using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using FluentAvalonia.UI.Controls.Primitives;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Holds the movement window at its field. Like that of the loop, it is dragged by its head and stays open until its close
// button, Escape, or another click on the button that opened it.
internal sealed class MovementFlyout : FAPickerFlyoutBase
{
    private readonly MovementViewModel _viewModel;
    private readonly MovementView _view;

    public MovementFlyout(MovementViewModel viewModel)
    {
        _viewModel = viewModel;
        _view = new MovementView { DataContext = viewModel };
        _view.Left += (_, _) => Hide();
        _view.LoopRequested += (_, _) => LoopRequested?.Invoke(this, EventArgs.Empty);
        viewModel.Ended += (_, _) => Hide();
        Closed += (_, _) => viewModel.Dispose();
    }

    // Raised when the window of the value's loop is asked for.
    public event EventHandler? LoopRequested;

    protected override Control CreatePresenter()
    {
        var presenter = new DraggablePickerFlyoutPresenter
        {
            Title = _viewModel.Title,
            HeadContent = new MovementPartSwitcher { DataContext = _viewModel },
            Width = 322,
            Content = _view,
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

    protected override void OnOpened()
    {
        base.OnOpened();
        Dispatcher.UIThread.Post(FocusFirstValue, DispatcherPriority.Input);
    }

    // The flyout itself gives the focus to the first button of the head.
    private void FocusFirstValue()
        => _view.GetVisualDescendants().OfType<InputElement>()
            .FirstOrDefault(part => part is { Focusable: true, IsEffectivelyEnabled: true, IsEffectivelyVisible: true })
            ?.Focus();

    protected override void OnConfirmed()
    {
    }

    protected override bool ShouldShowConfirmationButtons() => false;
}
