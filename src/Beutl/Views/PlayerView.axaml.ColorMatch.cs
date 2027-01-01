using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Beutl.ViewModels;
using Reactive.Bindings.Extensions;

namespace Beutl.Views;

// While colors are matched, the two elements take the place of the frame, and the bar of picking subjects ends that.
public partial class PlayerView
{
    private void SetupColorMatch()
    {
        // Not only the preview's own keys: the focus may be in one of the two seek bars.
        colorMatchView.KeyDown += (_, e) => e.Handled = HandleColorMatchKey(e);
        subjectPickBar.SizeChanged += (_, e) => colorMatchView.BarHeight = e.NewSize.Height + subjectPickBar.Margin.Bottom + 2;
    }

    private ColorMatchSession? ColorMatch => (DataContext as PlayerViewModel)?.ColorMatch.Value;

    private void SubscribeColorMatch(PlayerViewModel viewModel)
    {
        viewModel.ToneMappingMode.CombineLatest(viewModel.ToneMappingExposure)
            .ObserveOnUIDispatcher()
            .Subscribe(t => colorMatchView.SetToneMapping(t.First, t.Second))
            .DisposeWith(_disposables);
        viewModel.ColorMatch
            .ObserveOnUIDispatcher()
            .Subscribe(session =>
            {
                colorMatchView.Session?.Changed -= ShowColorMatch;
                colorMatchView.Session = session;
                session?.Changed += ShowColorMatch;
                colorMatchView.IsVisible = session is not null;
                ShowColorMatch();
                if (session is not null) Dispatcher.UIThread.Post(() => framePanel.Focus());
            })
            .DisposeWith(_disposables);
        Disposable.Create(() =>
        {
            colorMatchView.Session?.Changed -= ShowColorMatch;
            colorMatchView.Session = null;
            colorMatchView.IsVisible = false;
        }).DisposeWith(_disposables);
    }

    private void ShowColorMatch()
    {
        // While the bar leaves, it keeps the look it had.
        if (ColorMatch is not { } session) return;

        subjectPickMessage.Text = session.Message;
        subjectPickUndoButton.IsEnabled = session.CanUndo;
        subjectPickDoneButton.IsEnabled = session.CanApply;
    }

    private bool HandleColorMatchKey(KeyEventArgs e)
    {
        if (DataContext is not PlayerViewModel { ColorMatch.Value: not null } viewModel || e.KeyModifiers != KeyModifiers.None)
            return false;

        switch (e.Key)
        {
            case Key.Enter:
                viewModel.FinishColorMatch();
                return true;
            case Key.Escape:
                viewModel.CancelColorMatch();
                return true;
            default:
                return false;
        }
    }
}
